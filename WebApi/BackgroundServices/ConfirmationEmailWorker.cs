using Microsoft.Extensions.Options;
using Persistence.Email;
using WebApi.Email;

namespace WebApi.BackgroundServices;

public sealed class ConfirmationEmailWorker(IServiceScopeFactory scopes, TimeProvider clock,
    IOptions<ConfirmationEmailWorkerOptions> options, ILogger<ConfirmationEmailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        long? lastSample = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = settings.PollingInterval;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
                var processed = await processor.ProcessNextAsync(settings.LeaseDuration, stoppingToken);
                if (!stoppingToken.IsCancellationRequested &&
                    (lastSample is null || clock.GetElapsedTime(lastSample.Value) >= TimeSpan.FromMinutes(1)))
                {
                    lastSample = clock.GetTimestamp();
                    await processor.RecordQueueAsync(stoppingToken);
                }
                if (processed)
                    continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception)
            {
                logger.LogError("Activation job processing failed. Unfinished reservations expire automatically.");
                delay = settings.ErrorDelay;
            }

            await Task.Delay(delay, clock, stoppingToken);
        }
    }
}
