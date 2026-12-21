using Microsoft.AspNetCore.Routing;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace WebApi.Observability;

public static class LoggingConfiguration
{
    public static Serilog.Extensions.Hosting.ReloadableLogger CreateBootstrapLogger() => new LoggerConfiguration()
        .Enrich.WithProperty("Application", "IdentityApi")
        .WriteTo.Console(new CompactJsonFormatter())
        .CreateBootstrapLogger();

    public static IServiceCollection AddApplicationLogging(this IServiceCollection services,
        IConfiguration configuration, IHostEnvironment environment)
    {
        // Keep the process-wide static logger untouched: every host owns its logger.
        services.AddSerilog((provider, logger) =>
        {
            logger
                .ReadFrom.Configuration(configuration)
                .ReadFrom.Services(provider)
                .MinimumLevel.Override("OpenIddict", LogEventLevel.Error)
                .MinimumLevel.Override("Microsoft.AspNetCore.Identity", LogEventLevel.Error)
                .MinimumLevel.Override("Microsoft.AspNetCore.Authentication", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.AspNetCore.Mvc.ModelBinding", LogEventLevel.Warning)
                // Native debug messages include the peer endpoint or the unparsed header value.
                .MinimumLevel.Override("Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersMiddleware",
                    LogEventLevel.Warning)
                .Enrich.WithProperty("Application", "IdentityApi")
                .Enrich.FromLogContext()
                .Enrich.With(new ListeningAddressRedactor())
                .Enrich.WithProperty("Environment", environment.EnvironmentName);
        }, preserveStaticLogger: true);
        return services;
    }

    private sealed class ListeningAddressRedactor : ILogEventEnricher
    {
        public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
        {
            if (logEvent.Properties.GetValueOrDefault("RequestPath") is ScalarValue { Value: string path } &&
                (path.StartsWith("/api/admin/", StringComparison.OrdinalIgnoreCase) ||
                 path.StartsWith("/api/account/sessions/", StringComparison.OrdinalIgnoreCase)))
                logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty("RequestPath",
                    path.StartsWith("/api/admin/", StringComparison.OrdinalIgnoreCase) ? "/api/admin/[redacted]" : "/api/account/sessions/[redacted]"));
            if (logEvent.Properties.ContainsKey("address") &&
                logEvent.Properties.GetValueOrDefault("SourceContext") is ScalarValue { Value: "Microsoft.Hosting.Lifetime" })
                logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty("address", "[redacted]"));
        }
    }

    internal static string GetRouteTemplate(HttpContext context)
    {
        // Exception handling can clear the selected endpoint. Never fall back to the raw path.
        var endpoint = context.GetEndpoint()
            ?? context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Endpoint;
        return (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "[unmatched]";
    }

    public static IApplicationBuilder UseApplicationRequestLogging(this IApplicationBuilder app) =>
        app.UseSerilogRequestLogging(options =>
        {
            options.Logger = app.ApplicationServices.GetRequiredService<Serilog.ILogger>();
            options.GetLevel = (context, _, exception) =>
            {
                if (exception is not null || context.Response.StatusCode >= 500)
                    return LogEventLevel.Error;

                return context.Response.StatusCode == StatusCodes.Status200OK &&
                    GetRouteTemplate(context) is "/health/live" or "/health/ready"
                    ? LogEventLevel.Debug : LogEventLevel.Information;
            };
            options.EnrichDiagnosticContext = (diagnostic, context) =>
                diagnostic.Set("RequestId", context.TraceIdentifier);
            options.GetMessageTemplateProperties = (context, _, elapsed, statusCode) =>
            [
                new LogEventProperty("RequestMethod", new ScalarValue(context.Request.Method)),
                new LogEventProperty("RequestPath", new ScalarValue(GetRouteTemplate(context))),
                new LogEventProperty("StatusCode", new ScalarValue(statusCode)),
                new LogEventProperty("Elapsed", new ScalarValue(elapsed))
            ];
        });
}
