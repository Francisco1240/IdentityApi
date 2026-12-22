using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using WebApi.Controllers;
using WebApi.RateLimiting;

namespace WebApi.Authentication;

internal sealed class HideIdentityServer : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers.Where(c =>
            c.ControllerType == typeof(AccountController) ||
            c.ControllerType == typeof(ProtocolController) || c.ControllerType == typeof(AdministrationController)).ToArray())
            application.Controllers.Remove(controller);
    }
}

internal static class IdentityProtection
{
    internal static void UseIdentityProtection(this WebApplication app)
    {
        var limiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        {
            var ip = http.Connection.RemoteIpAddress;
            if (ip?.IsIPv4MappedToIPv6 == true) ip = ip.MapToIPv4();
            var category = http.Request.Path switch
            {
                var path when path.StartsWithSegments("/account/forgot-password") && HttpMethods.IsPost(http.Request.Method) => "Recovery",
                var path when path.StartsWithSegments("/account/mfa/recover") && HttpMethods.IsPost(http.Request.Method) => "MfaRecovery",
                var path when path.StartsWithSegments("/account") || path.StartsWithSegments("/api/account") => "Account",
                var path when path.StartsWithSegments("/connect/revocation") => "Revocation",
                var path when path.StartsWithSegments("/api/admin") => "Admin",
                _ => "Protocol"
            };
            return RateLimitPartition.GetFixedWindowLimiter(category + ":" + ip, _ => new()
            {
                PermitLimit = app.Configuration.GetValue("OAuth:Limits:" + category, category switch
                {
                    "Recovery" or "MfaRecovery" => 5, "Account" => 10, "Revocation" => 30, "Admin" => 240, _ => 60
                }),
                Window = TimeSpan.FromMinutes(category is "Recovery" or "MfaRecovery" ? 15 : 1)
            });
        });
        app.Lifetime.ApplicationStopped.Register(limiter.Dispose);
        app.UseWhen(h => h.Request.Path.StartsWithSegments("/.well-known") ||
            h.Request.Path.StartsWithSegments("/connect/token") || h.Request.Path.StartsWithSegments("/connect/userinfo") ||
            h.Request.Path.StartsWithSegments("/connect/revocation"), branch => branch.UseCors("OAuth"));
        app.UseWhen(h => h.Request.Path.StartsWithSegments("/account") ||
            h.Request.Path.StartsWithSegments("/connect") || h.Request.Path.StartsWithSegments("/api/admin") ||
            h.Request.Path.StartsWithSegments("/api/account"), branch =>
        {
            branch.Use(async (http, next) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!http.Request.IsHttps)
                {
                    http.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'";
                using var lease = await limiter.AcquireAsync(http, 1, http.RequestAborted);
                if (!lease.IsAcquired)
                {
                    http.Response.Headers.RetryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var delay)
                        ? Math.Ceiling(delay.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture) : "60";
                    await Results.Problem(statusCode: 429).ExecuteAsync(http);
                    return;
                }
                await next();
            });
            branch.UseRateLimiter();
            branch.Use(RateLimitingConfiguration.LimitBodyAsync);
        });
    }
}
