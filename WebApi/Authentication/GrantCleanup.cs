using Persistence.Identity;
using OpenIddict.Abstractions;

namespace WebApi.Authentication;

internal sealed class GrantCleanup(IServiceScopeFactory factory, ILogger<GrantCleanup> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(12));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = factory.CreateAsyncScope();
                var cutoff = DateTimeOffset.UtcNow.AddDays(-31);
                await scope.ServiceProvider.GetRequiredService<SessionRevocationService>().PruneAsync(cutoff, stoppingToken);
                var tokens = await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>()
                    .PruneAsync(cutoff, stoppingToken);
                var grants = await scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>()
                    .PruneAsync(cutoff, stoppingToken);
                log.LogInformation("Pruned {Tokens} tokens and {Grants} grants.", tokens, grants);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError("Grant cleanup failed ({Type}).", e.GetType().Name);
            }
        }
    }
}
