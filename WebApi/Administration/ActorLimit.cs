using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace WebApi.Administration;

public sealed class ActorLimit(IConfiguration config) : IAsyncActionFilter, IDisposable
{
    private readonly PartitionedRateLimiter<HttpContext> limiter = PartitionedRateLimiter.Create<HttpContext, string>(h =>
    {
        var read = HttpMethods.IsGet(h.Request.Method);
        var key = read ? "Read" : "Write";
        return RateLimitPartition.GetFixedWindowLimiter(key + h.User.FindFirst("sub")?.Value, _ => new()
        {
            PermitLimit = config.GetValue("OAuth:Limits:" + key, read ? 120 : 30),
            Window = TimeSpan.FromMinutes(1)
        });
    });

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        using var lease = limiter.AttemptAcquire(context.HttpContext);
        if (lease.IsAcquired) await next();
        else
        {
            context.HttpContext.Response.Headers.RetryAfter = "60";
            context.Result = new ObjectResult(new ProblemDetails { Status = 429, Title = "Too Many Requests" })
                { StatusCode = 429 };
        }
    }

    public void Dispose() => limiter.Dispose();
}
