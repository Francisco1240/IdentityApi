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
                using (var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    budget.CancelAfter(TimeSpan.FromSeconds(5));
                    try { await scope.ServiceProvider.GetRequiredService<SecurityMail>().PromoteAsync(budget.Token); }
                    catch (Exception) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogError("Security notification transfer failed. Pending obligations remain durable.");
                    }
                }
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
                logger.LogError("Email job processing failed. Unfinished reservations expire automatically.");
                delay = settings.ErrorDelay;
            }

            await Task.Delay(delay, clock, stoppingToken);
        }
    }
}
