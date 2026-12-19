using Application.Abstractions.Email;
using Microsoft.Extensions.DependencyInjection;
using Persistence;

namespace WebApi.IntegrationTests;

public sealed class ConfirmationEmailDeliveryTests
{
    [Fact]
    public async Task ScopedDelivery_PropagatesCancellationBeforeLookupAndSkipsEmptyIdentifiers()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        using var other = factory.Services.CreateScope();
        var delivery = scope.ServiceProvider.GetRequiredService<IConfirmationEmailDelivery>();
        Assert.Same(delivery, scope.ServiceProvider.GetRequiredService<IConfirmationEmailDelivery>());
        Assert.NotSame(delivery, other.ServiceProvider.GetRequiredService<IConfirmationEmailDelivery>());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            delivery.SendReservedAsync(Guid.NewGuid(), Guid.NewGuid(), new CancellationToken(true)));
        Assert.Equal(ConfirmationEmailDeliveryOutcome.Ineligible, await delivery.SendReservedAsync(Guid.NewGuid(), Guid.Empty, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnavailableStore_ReturnsOnlyDeliveryFailure()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var delivery = scope.ServiceProvider.GetRequiredService<IConfirmationEmailDelivery>();
        // Fail the lookup locally without opening a database connection.
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().DisposeAsync();

        var result = await delivery.SendReservedAsync(Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal(ConfirmationEmailDeliveryOutcome.TransientFailure, result);
    }
}
