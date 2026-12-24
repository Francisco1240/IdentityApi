using Application.Abstractions.Email;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using WebApi.Email;

namespace WebApi.IntegrationTests;

public sealed class ConfirmationEmailDeliveryTests
{
    [Fact]
    public async Task ReservationLimit_IsSharedByWorkerAndProcessor()
    {
        var max = ConfirmationEmailJobProcessor.MaximumLease;
        Assert.Equal(TimeSpan.FromMinutes(10), max);
        Assert.True(new ConfirmationEmailWorkerOptions { LeaseDuration = max }.IsValid());
        var invalid = max.Add(TimeSpan.FromTicks(1));
        Assert.False(new ConfirmationEmailWorkerOptions { LeaseDuration = invalid }.IsValid());
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            processor.ProcessNextAsync(invalid, TestContext.Current.CancellationToken));
    }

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
    public async Task DisposedStore_ReturnsSanitizedPermanentFailure()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var delivery = scope.ServiceProvider.GetRequiredService<IConfirmationEmailDelivery>();
        // Fail the lookup locally without opening a database connection.
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().DisposeAsync();

        var result = await delivery.SendReservedAsync(Guid.NewGuid(), Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal(ConfirmationEmailDeliveryOutcome.PermanentFailure, result);
    }
}
