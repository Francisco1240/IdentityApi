using Microsoft.Extensions.Options;
using Persistence.Identity;

namespace WebApi.BackgroundServices;

internal sealed class PendingRegistrationCleanupWorker(IServiceScopeFactory scopes, TimeProvider clock,
    IOptions<RegistrationOptions> options, ILogger<PendingRegistrationCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(settings.CleanupIntervalHours), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                int count;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var cleanup = scope.ServiceProvider.GetRequiredService<PendingRegistrationCleanup>();
                    count = await cleanup.DeleteBatchAsync(stoppingToken);
                } while (count == settings.CleanupBatchSize && !stoppingToken.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception)
            {
                logger.LogError("Pending registration cleanup failed. Will retry at the next interval.");
            }
        }
    }
}
