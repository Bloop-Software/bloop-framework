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

namespace Bloop.AWS.Lambda;

// Logging and telemetry for a handler that owns its container. Without an OTLP endpoint
// every log goes to the console, which Lambda forwards to CloudWatch. With one, logs,
// traces and metrics are exported there and the console keeps only errors, so CloudWatch
// stays a record of what went wrong when the export itself could not run.
public sealed class LambdaTelemetry(IServiceProvider services)
{
    private const int FlushTimeoutMilliseconds = 2000;

    private TracerProvider? _tracerProvider;
    private MeterProvider? _meterProvider;
    private LoggerProvider? _loggerProvider;

    // The providers only begin collecting once they have been resolved.
    public void Start()
    {
        _tracerProvider = services.GetService<TracerProvider>();
        _meterProvider = services.GetService<MeterProvider>();
        _loggerProvider = services.GetService<LoggerProvider>();
    }

    // Lambda freezes the process as soon as a response is returned, so anything still
    // buffered at that point would be lost.
    public void Flush()
    {
        _tracerProvider?.ForceFlush(FlushTimeoutMilliseconds);
        _meterProvider?.ForceFlush(FlushTimeoutMilliseconds);
        _loggerProvider?.ForceFlush(FlushTimeoutMilliseconds);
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
