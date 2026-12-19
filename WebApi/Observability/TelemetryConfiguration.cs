using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace WebApi.Observability;

public static class TelemetryConfiguration
{
    public static IServiceCollection AddApplicationTelemetry(this IServiceCollection services,
        IConfiguration configuration, IHostEnvironment environment)
    {
        var exportEnabled = configuration.GetValue<bool>("OpenTelemetry:OtlpEnabled");
        if (exportEnabled && (!Uri.TryCreate(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"],
                UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https")))
            throw new InvalidOperationException("OTLP requires an explicit HTTP(S) OTEL_EXPORTER_OTLP_ENDPOINT.");

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(configuration["OTEL_SERVICE_NAME"] ?? "IdentityApi",
                    serviceVersion: typeof(Program).Assembly.GetName().Version?.ToString())
                .AddAttributes([new KeyValuePair<string, object>(
                    "deployment.environment.name", environment.EnvironmentName)]))
            .WithTracing(tracing =>
            {
                tracing.AddAspNetCoreInstrumentation(options =>
                    {
                        options.EnrichWithHttpResponse = (activity, response) =>
                        {
                            // A rejected route value can be sensitive. Keep the route template.
                            if (response.StatusCode >= StatusCodes.Status400BadRequest)
                            {
                                activity.SetTag("url.path", null);
                                activity.SetTag("url.query", null);
                            }
                        };
                    })
                    .AddHttpClientInstrumentation()
                    // Npgsql already emits activities; no additional instrumentation package is needed.
                    .AddSource("Npgsql")
                    .AddProcessor(_ => new NpgsqlTraceSanitizer());
                if (exportEnabled)
                    tracing.AddOtlpExporter();
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter("Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Server.Kestrel",
                    "Microsoft.AspNetCore.RateLimiting", "System.Runtime", Persistence.Email.ConfirmationEmailMetrics.MeterName);
                if (exportEnabled)
                    metrics.AddOtlpExporter();
            });

        // Serilog remains the only log provider. Do not register OpenTelemetry logging here.
        return services;
    }
}
