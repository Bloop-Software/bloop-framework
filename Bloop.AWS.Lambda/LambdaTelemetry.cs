using Bloop.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;

namespace Bloop.AWS.Lambda;

// Logging and telemetry for a handler that owns its container. Logs always go to the
// console, which Lambda forwards to CloudWatch. When an OTLP endpoint is configured,
// logs, traces and metrics are also exported there.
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

            var console = new LoggerConfiguration()
                .MinimumLevel.Information()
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
                        options.AddOtlpExporter();
                    });
            });

            if (useOtlp)
            {
                services.AddSingleton(_ => Sdk.CreateTracerProviderBuilder()
                    .ConfigureResource(resource => resource.AddService(serviceName))
                    .AddHttpClientInstrumentation(options =>
                        options.FilterHttpRequestMessage = request => !request.HasSensitiveAddress())
                    .AddOtlpExporter()
                    .Build());

                services.AddSingleton(_ => Sdk.CreateMeterProviderBuilder()
                    .ConfigureResource(resource => resource.AddService(serviceName))
                    .AddHttpClientInstrumentation()
                    .AddOtlpExporter()
                    .Build());
            }

            services.AddSingleton<LambdaTelemetry>();
            return services;
        }
    }
}
