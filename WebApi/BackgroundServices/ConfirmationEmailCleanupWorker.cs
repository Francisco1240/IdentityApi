using Microsoft.Extensions.Options;
using Persistence.Email;

namespace WebApi.BackgroundServices;

internal sealed class ConfirmationEmailCleanupWorker(IServiceScopeFactory scopes, TimeProvider clock,
    IOptions<ConfirmationEmailPolicyOptions> options, ILogger<ConfirmationEmailCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var policy = options.Value;
        using var timer = new PeriodicTimer(policy.CleanupInterval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var started = clock.GetTimestamp();
            try
            {
                var moreAbandoned = true;
                while (!stoppingToken.IsCancellationRequested)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var cleanup = scope.ServiceProvider.GetRequiredService<ConfirmationEmailCleanup>();
                    if (moreAbandoned)
                        moreAbandoned = await cleanup.ResolveAbandonedAttemptsAsync(stoppingToken) == policy.CleanupBatchSize;
                    var (jobs, attempts) = await cleanup.DeleteBatchAsync(stoppingToken);
                    if (!moreAbandoned && jobs < policy.CleanupBatchSize && attempts < policy.CleanupBatchSize)
                        break;
                }
                stoppingToken.ThrowIfCancellationRequested();
                ConfirmationEmailMetrics.CleanupFinished(clock.GetElapsedTime(started), succeeded: true);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception)
            {
                ConfirmationEmailMetrics.CleanupFinished(clock.GetElapsedTime(started), succeeded: false);
                logger.LogError("Activation email cleanup failed. Will retry at the next interval.");
            }
        }
    }
}
