using Microsoft.AspNetCore.Routing;
using Serilog;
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
                .Enrich.WithProperty("Application", "IdentityApi")
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Environment", environment.EnvironmentName);
        }, preserveStaticLogger: true);
        return services;
    }

    public static IApplicationBuilder UseApplicationRequestLogging(this IApplicationBuilder app) =>
        app.UseSerilogRequestLogging(options =>
        {
            options.Logger = app.ApplicationServices.GetRequiredService<Serilog.ILogger>();
            options.GetLevel = (context, _, exception) =>
            {
                if (exception is not null || context.Response.StatusCode >= 500)
                    return LogEventLevel.Error;

                var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
                return context.Response.StatusCode == StatusCodes.Status200OK &&
                    route is "/health/live" or "/health/ready"
                    ? LogEventLevel.Debug : LogEventLevel.Information;
            };
            options.EnrichDiagnosticContext = (diagnostic, context) =>
                diagnostic.Set("RequestId", context.TraceIdentifier);
            options.GetMessageTemplateProperties = (context, _, elapsed, statusCode) =>
            {
                // Never log route values, query strings, or the raw path of unmatched requests.
                var endpoint = context.GetEndpoint()
                    ?? context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Endpoint;
                return
                [
                    new LogEventProperty("RequestMethod", new ScalarValue(context.Request.Method)),
                    new LogEventProperty("RequestPath", new ScalarValue(
                        (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "[unmatched]")),
                    new LogEventProperty("StatusCode", new ScalarValue(statusCode)),
                    new LogEventProperty("Elapsed", new ScalarValue(elapsed))
                ];
            };
        });
}
