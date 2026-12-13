using Bloop.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;
using System.Diagnostics;

namespace Bloop.AWS.Lambda;

// Logging and telemetry for a handler that owns its container. Without an OTLP endpoint
// every log goes to the console, which Lambda forwards to CloudWatch. With one, logs,
// traces and metrics are exported there and the console keeps only errors, so CloudWatch
// stays a record of what went wrong when the export itself could not run.
public sealed class LambdaTelemetry(IServiceProvider services)
{
    private static readonly TimeSpan FlushBudget = TimeSpan.FromSeconds(2);

    private IReadOnlyList<Func<int, bool>> _flushes = [];
    private long _pausedUntil;

    // How long flushing is left alone after one that did not finish in time. The caller
    // waits for every flush, so an endpoint that has stopped answering would otherwise
    // add the whole budget to every request.
    internal TimeSpan PauseAfterTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // The providers only begin collecting once they have been resolved.
    public void Start()
    {
        var tracerProvider = services.GetService<TracerProvider>();
        var meterProvider = services.GetService<MeterProvider>();
        var loggerProvider = services.GetService<LoggerProvider>();

        Start(
            tracerProvider == null ? null : tracerProvider.ForceFlush,
            meterProvider == null ? null : meterProvider.ForceFlush,
            loggerProvider == null ? null : loggerProvider.ForceFlush);
    }

    internal void Start(params Func<int, bool>?[] flushes) => _flushes = [.. flushes.OfType<Func<int, bool>>()];

    // Lambda freezes the process as soon as a response is returned, so anything still
    // buffered at that point would be lost. The budget is for all of it together, and
    // never more than the invocation has left.
    public void Flush(TimeSpan available)
    {
        if (_flushes.Count == 0 || Stopwatch.GetTimestamp() < Volatile.Read(ref _pausedUntil))
            return;

        var budget = available < FlushBudget ? available : FlushBudget;
        var started = Stopwatch.GetTimestamp();

        foreach (var flush in _flushes)
        {
            var left = (int)(budget - Stopwatch.GetElapsedTime(started)).TotalMilliseconds;

            // Out of time is the invocation's doing, and says nothing about the endpoint.
            if (left <= 0)
                return;

            if (!flush(left))
            {
                Volatile.Write(
                    ref _pausedUntil,
                    Stopwatch.GetTimestamp() + (long)(PauseAfterTimeout.TotalSeconds * Stopwatch.Frequency));
                return;
            }
        }
    }
}

public static class LambdaTelemetryExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddLambdaTelemetry(IConfiguration configuration)
        {
            var useOtlp = !string.IsNullOrEmpty(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
            var serviceName = configuration["OTEL_SERVICE_NAME"] ?? "bloop";

            // The exporter reads its endpoint from the environment by itself. The headers
            // carry the credential, which may come from a secret instead, so they are
            // taken from configuration.
            void ConfigureExporter(OtlpExporterOptions exporter)
            {
                var headers = configuration["OTEL_EXPORTER_OTLP_HEADERS"];
                if (!string.IsNullOrEmpty(headers))
                    exporter.Headers = headers;
            }

            var console = new LoggerConfiguration()
                .MinimumLevel.Is(useOtlp ? LogEventLevel.Error : LogEventLevel.Information)
                .Enrich.FromLogContext()
                .Destructure.With<SensitiveDestructuringPolicy>()
                .WriteTo.Console()
                .CreateLogger();

            var databaseCommandLevel = LambdaLogging.DatabaseCommandLevel(configuration);

            services.AddLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddSerilog(console, dispose: true);

                if (useOtlp)
                    logging.AddOpenTelemetry(options =>
                    {
                        options.SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(serviceName));
                        options.IncludeFormattedMessage = true;
                        options.AddOtlpExporter(ConfigureExporter);
                    });

                // A provider's own rule outranks one made for every provider, and the
                // console's lets everything through, so the rule is made for each by name.
                logging.AddFilter(LambdaLogging.DatabaseCommandCategory, databaseCommandLevel);
                logging.AddFilter<Serilog.Extensions.Logging.SerilogLoggerProvider>(
                    LambdaLogging.DatabaseCommandCategory, databaseCommandLevel);
                logging.AddFilter<OpenTelemetryLoggerProvider>(LambdaLogging.DatabaseCommandCategory, databaseCommandLevel);
            });

            if (useOtlp)
            {
                services.AddSingleton(_ => Sdk.CreateTracerProviderBuilder()
                    .ConfigureResource(resource => resource.AddService(serviceName))
                    .AddHttpClientInstrumentation(options =>
                        options.FilterHttpRequestMessage = request => !request.HasSensitiveAddress())
                    .AddOtlpExporter(ConfigureExporter)
                    .Build());

                services.AddSingleton(_ => Sdk.CreateMeterProviderBuilder()
                    .ConfigureResource(resource => resource.AddService(serviceName))
                    .AddHttpClientMetrics()
                    .AddOtlpExporter(ConfigureExporter)
                    .Build());
            }

            services.AddSingleton<LambdaTelemetry>();
            return services;
        }
    }

    extension(MeterProviderBuilder metrics)
    {
        // The HTTP client's own measurements, and those of the name lookups under them. A
        // lookup is labelled with the name looked up, and some names are chosen by users (a
        // calendar feed's host), so each would become a series of its own: lookups are kept
        // without the name. Requests to such addresses are measured apart from these by
        // PublicInternetHttpHandler, so the hosts labelling requests here are the fixed ones
        // the platform itself calls.
        internal MeterProviderBuilder AddHttpClientMetrics() =>
            metrics
                .AddHttpClientInstrumentation()
                .AddView("dns.lookup.duration", new MetricStreamConfiguration { TagKeys = ["error.type"] });
    }
}

// Entity Framework logs every command it runs, with its text, at Information. That is
// several entries for each request, far more than everything else a request logs, and
// logs are paid for by volume, so commands are logged from Warning unless a deployment
// asks for more while something is being looked into.
public static class LambdaLogging
{
    public const string DatabaseCommandLevelSetting = "Bloop:Logging:DatabaseCommandLevel";

    internal const string DatabaseCommandCategory = "Microsoft.EntityFrameworkCore.Database.Command";

    internal static LogLevel DatabaseCommandLevel(IConfiguration configuration)
    {
        var setting = configuration[DatabaseCommandLevelSetting];
        if (string.IsNullOrWhiteSpace(setting))
            return LogLevel.Warning;

        return Enum.TryParse<LogLevel>(setting, ignoreCase: true, out var level) && Enum.IsDefined(level)
            ? level
            : throw new InvalidOperationException(
                $"{DatabaseCommandLevelSetting} must be one of {string.Join(", ", Enum.GetNames<LogLevel>())}");
    }
}
