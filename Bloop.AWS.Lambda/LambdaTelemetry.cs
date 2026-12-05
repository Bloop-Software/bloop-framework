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
                    .AddHttpClientInstrumentation()
                    .AddOtlpExporter(ConfigureExporter)
                    .Build());
            }

            services.AddSingleton<LambdaTelemetry>();
            return services;
        }
    }
}
