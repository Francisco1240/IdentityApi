using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace WebApi.RateLimiting;

public static class RateLimitingConfiguration
{
    private const int MaxBodyBytes = 16 * 1024;

    public static void AddUserRateLimiting(this IServiceCollection services)
    {
        services.AddOptions<UserRequestLimits>().BindConfiguration("RateLimiting")
            .Validate(limits => limits.IsValid(), "Invalid user request limits.")
            .ValidateOnStart();

        services.AddRateLimiter();
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<UserRequestLimits>>((options, settings) =>
        {
            var limits = settings.Value;
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) => Reject(context.HttpContext);
            options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                    Concurrent("users", limits.MaxConcurrentRequests)),
                PartitionedRateLimiter.Create<HttpContext, string>(http =>
                    Policy(http) switch
                    {
                        nameof(limits.Register) => Concurrent("register", limits.MaxConcurrentRegistrations),
                        nameof(limits.ActivateAccount) => Concurrent("activate", limits.MaxConcurrentActivations),
                        _ => RateLimitPartition.GetNoLimiter("other")
                    }));

            options.AddPolicy(nameof(limits.Register), new IpPolicy(limits.Register));
            options.AddPolicy(nameof(limits.ResendConfirmation), new IpPolicy(limits.ResendConfirmation));
            options.AddPolicy(nameof(limits.ActivateAccount), new IpPolicy(limits.ActivateAccount));
        });
    }

    private static RateLimitPartition<string> Concurrent(string key, int limit) =>
        RateLimitPartition.GetConcurrencyLimiter(key, _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = limit,
            QueueLimit = 0
        });

    private static string? Policy(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;

    public static void UseUserRequestLimits(this WebApplication app) =>
        app.UseWhen(http => Policy(http) is nameof(UserRequestLimits.Register)
            or nameof(UserRequestLimits.ActivateAccount) or nameof(UserRequestLimits.ResendConfirmation), branch =>
        {
            branch.UseRateLimiter();
            branch.Use(LimitBodyAsync);
        });

    internal static string ClientIp(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip?.IsIPv4MappedToIPv6 == true) ip = ip.MapToIPv4();
        return ip?.ToString() ?? "unknown";
    }

    private sealed class IpPolicy(UserRequestLimits.Window window) : IRateLimiterPolicy<string>
    {
        public RateLimitPartition<string> GetPartition(HttpContext http)
        {
            return RateLimitPartition.GetSlidingWindowLimiter(ClientIp(http), _ =>
                new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = window.PermitLimit,
                    Window = TimeSpan.FromMinutes(window.WindowMinutes),
                    SegmentsPerWindow = window.WindowMinutes,
                    QueueLimit = 0
                });
        }

        public Func<OnRejectedContext, CancellationToken, ValueTask> OnRejected => (context, _) =>
        {
            // A full window is a conservative fallback when the sliding limiter has no estimate.
            var delay = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)
                ? retry : TimeSpan.FromMinutes(window.WindowMinutes);
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Max(1, Math.Ceiling(delay.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
            return Reject(context.HttpContext);
        };
    }

    private static ValueTask Reject(HttpContext http) => new(Problem(http, StatusCodes.Status429TooManyRequests,
        "Request.RateLimitExceeded", "Too Many Requests", "Too many requests. Please try again later."));

    private static Task Problem(HttpContext http, int status, string type, string title, string detail)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.Problem(statusCode: status, type: type, title: title, detail: detail).ExecuteAsync(http);
    }

    internal static async Task LimitBodyAsync(HttpContext http, RequestDelegate next)
    {
        var request = http.Request;
        if (request.ContentLength <= MaxBodyBytes)
        {
            await next(http);
            return;
        }

        // For streamed bodies read at most one byte beyond the limit before MVC binds JSON.
        if (request.ContentLength is null)
        {
            var original = request.Body;
            var buffer = new byte[MaxBodyBytes + 1];
            var count = await original.ReadAtLeastAsync(buffer, buffer.Length, false, http.RequestAborted);
            if (count <= MaxBodyBytes)
            {
                using var body = new MemoryStream(buffer, 0, count, writable: false);
                request.Body = body;
                try { await next(http); }
                finally { request.Body = original; }
                return;
            }
        }

        await Problem(http, StatusCodes.Status413PayloadTooLarge, "Request.BodyTooLarge",
            "Content Too Large", "The request body exceeds 16 KiB.");
    }
}
