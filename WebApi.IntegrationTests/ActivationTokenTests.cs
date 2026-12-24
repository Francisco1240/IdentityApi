using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Persistence.Identity;

namespace WebApi.IntegrationTests;

public sealed class ActivationTokenTests
{
    private const string Purpose = "IdentityApi.AccountActivation.v1";

    [Fact]
    public async Task NativeProvider_RequiresConfirmedEmailAndIssuesOneDayTokens()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var manager = services.GetRequiredService<UserManager<ApplicationUser>>();
        var options = manager.Options.Tokens;

        Assert.True(manager.Options.SignIn.RequireConfirmedEmail);
        Assert.Equal(TokenOptions.DefaultProvider, options.EmailConfirmationTokenProvider);
        Assert.Equal(typeof(DataProtectorTokenProvider<ApplicationUser>),
            options.ProviderMap[options.EmailConfirmationTokenProvider].ProviderType);
        Assert.Equal(TimeSpan.FromDays(1),
            services.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>().Value.TokenLifespan);
        Assert.Equal("IdentityApi",
            services.GetRequiredService<IOptions<DataProtectionOptions>>().Value.ApplicationDiscriminator);
    }

    [Fact]
    public async Task ActivationToken_RejectsTamperingAndChangesToUserPurposeOrStamp()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { SecurityStamp = Guid.NewGuid().ToString() };
        var token = await manager.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, Purpose);

        Task<bool> Verify(ApplicationUser account, string value) =>
            manager.VerifyUserTokenAsync(account, TokenOptions.DefaultProvider, Purpose, value);

        Assert.True(await Verify(user, token));
        var bytes = Convert.FromBase64String(token);
        bytes[^1] ^= 1;
        Assert.False(await Verify(user, Convert.ToBase64String(bytes)));
        Assert.False(await Verify(new ApplicationUser { SecurityStamp = user.SecurityStamp }, token));
        Assert.False(await Verify(user, await manager.GeneratePasswordResetTokenAsync(user)));
        user.SecurityStamp = Guid.NewGuid().ToString();
        Assert.False(await Verify(user, token));
        Assert.False(user.EmailConfirmed);
    }
}
