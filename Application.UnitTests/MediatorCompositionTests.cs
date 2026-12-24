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
        services.AddScoped<IConfirmationEmailScheduler, SchedulerStub>();
        services.AddScoped<IAccountActivationService, ConfirmationStub>();
        // Validate the full handler graph. Registration must never resolve administration.
        services.AddScoped<IAccountSessions>(_ => throw new InvalidOperationException());
        services.AddScoped<IUserAdministration>(_ => throw new InvalidOperationException());
        services.AddScoped<IRoleAdministration>(_ => throw new InvalidOperationException());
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
        var result = await sender.Send(new RegisterUserCommand("user@example.test"), TestContext.Current.CancellationToken);
        var registration = (RegistrationStub)first.ServiceProvider.GetRequiredService<IUserRegistrationService>();
        Assert.Same(registration.Result, result);
        Assert.Equal(1, registration.Calls);
        Assert.True(result.IsSuccess);
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ISender>());
    }
}
