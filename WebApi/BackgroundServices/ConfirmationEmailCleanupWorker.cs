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
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var cleanup = scope.ServiceProvider.GetRequiredService<ConfirmationEmailCleanup>();
                    var (jobs, attempts) = await cleanup.DeleteBatchAsync(stoppingToken);
                    if (jobs < policy.CleanupBatchSize && attempts < policy.CleanupBatchSize)
                        break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception)
            {
                logger.LogError("Activation email cleanup failed. Will retry at the next interval.");
            }
        }
    }
}
