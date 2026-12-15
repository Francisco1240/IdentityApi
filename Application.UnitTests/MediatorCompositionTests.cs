using Mediator;
using Application.Abstractions.Email;
using Microsoft.Extensions.DependencyInjection;
using Application.Abstractions.Identity;
using Application.Users.RegisterUser;

namespace Application.UnitTests;

public sealed class MediatorCompositionTests
{
    [Fact]
    public async Task Registration_ResolvesScopedSenderAndDispatchesRegisterUser()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddScoped<IUserRegistrationService, RegistrationStub>();
        services.AddScoped<IConfirmationEmailDelivery, DeliveryStub>();
        services.AddScoped<IEmailConfirmationService, ConfirmationStub>();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var sender = first.ServiceProvider.GetRequiredService<ISender>();
        Assert.Same(sender, first.ServiceProvider.GetRequiredService<ISender>());
        Assert.NotSame(sender, second.ServiceProvider.GetRequiredService<ISender>());
        var result = await sender.Send(new RegisterUserCommand("user@example.test", "synthetic pass phrase"), TestContext.Current.CancellationToken);
        var registration = (RegistrationStub)first.ServiceProvider.GetRequiredService<IUserRegistrationService>();
        Assert.Same(registration.Result, result);
        Assert.Equal(1, registration.Calls);
        var delivery = (DeliveryStub)first.ServiceProvider.GetRequiredService<IConfirmationEmailDelivery>();
        Assert.Equal(result.Value.UserId, Assert.Single(delivery.Requests));
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ISender>());
    }
}
