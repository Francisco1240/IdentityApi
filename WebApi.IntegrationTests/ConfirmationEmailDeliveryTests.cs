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
            delivery.SendByIdAsync(Guid.NewGuid(), new CancellationToken(true)));
        Assert.True((await delivery.SendByIdAsync(Guid.Empty, TestContext.Current.CancellationToken)).IsSuccess);
        Assert.True((await delivery.SendByEmailAsync(" ", TestContext.Current.CancellationToken)).IsSuccess);
    }

    [Fact]
    public async Task UnavailableStore_ReturnsOnlyDeliveryFailure()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var delivery = scope.ServiceProvider.GetRequiredService<IConfirmationEmailDelivery>();
        // Fail the lookup locally without opening a database connection.
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().DisposeAsync();

        var result = await delivery.SendByEmailAsync("private@example.test", TestContext.Current.CancellationToken);

        Assert.Same(ConfirmationEmailErrors.DeliveryFailed, result.Error);
    }
}
