using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Persistence.Identity;

namespace WebApi.IntegrationTests;

public sealed class EmailConfirmationTokenTests
{
    // Token generation and verification only need the ID and security stamp from the EF store.
    private static ApplicationUser NewUser() => new() { SecurityStamp = Guid.NewGuid().ToString() };

    private static Task<bool> VerifyAsync(
        UserManager<ApplicationUser> manager, ApplicationUser user, string token) =>
        manager.VerifyUserTokenAsync(user, manager.Options.Tokens.EmailConfirmationTokenProvider,
            UserManager<ApplicationUser>.ConfirmEmailTokenPurpose, token);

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

        var user = NewUser();
        var token = await manager.GenerateEmailConfirmationTokenAsync(user);
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.True(await VerifyAsync(manager, user, token));
        Assert.False(user.EmailConfirmed);
    }

    [Fact]
    public async Task Confirmation_RejectsTamperedTokenWithoutUpdatingUser()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        var token = await manager.GenerateEmailConfirmationTokenAsync(user);
        var bytes = Convert.FromBase64String(token);
        bytes[^1] ^= 1;

        var result = await manager.ConfirmEmailAsync(user, Convert.ToBase64String(bytes));

        Assert.False(result.Succeeded);
        Assert.Equal("InvalidToken", Assert.Single(result.Errors).Code);
        Assert.False(user.EmailConfirmed);
    }

    [Fact]
    public async Task Token_IsBoundToUserPurposeAndSecurityStamp()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        var token = await manager.GenerateEmailConfirmationTokenAsync(user);
        Assert.True(await VerifyAsync(manager, user, token));

        var other = new ApplicationUser { SecurityStamp = user.SecurityStamp };
        Assert.False(await VerifyAsync(manager, other, token));
        Assert.False(await VerifyAsync(manager, user, await manager.GeneratePasswordResetTokenAsync(user)));

        user.SecurityStamp = Guid.NewGuid().ToString();
        Assert.False(await VerifyAsync(manager, user, token));
    }

    [Fact]
    public async Task ExpiredToken_CannotConfirmEmail()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        var token = await manager.GenerateEmailConfirmationTokenAsync(user);
        Assert.True(await VerifyAsync(manager, user, token));

        // Only this isolated host sees an expiry in the past. No clock changes or sleeps.
        var options = scope.ServiceProvider.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>();
        options.Value.TokenLifespan = TimeSpan.FromMinutes(-1);
        var result = await manager.ConfirmEmailAsync(user, token);

        Assert.False(result.Succeeded);
        Assert.Equal("InvalidToken", Assert.Single(result.Errors).Code);
        Assert.False(user.EmailConfirmed);
    }

    [Fact]
    public async Task Restart_RequiresSamePersistedKeysAndApplicationName()
    {
        var directory = Directory.CreateTempSubdirectory("identityapi-keys-");
        try
        {
            var user = NewUser();
            string token;
            await using (var first = new ApiFactory(keysPath: directory.FullName))
            {
                using var scope = first.Services.CreateScope();
                var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                token = await manager.GenerateEmailConfirmationTokenAsync(user);
            }

            Assert.NotEmpty(directory.GetFiles("key-*.xml"));
            await using var second = new ApiFactory(keysPath: directory.FullName);
            using var secondScope = second.Services.CreateScope();
            var users = secondScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True(await VerifyAsync(users, user, token));

            await using var otherApp = second.WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.AddDataProtection().SetApplicationName("OtherApp")));
            using var otherScope = otherApp.Services.CreateScope();
            var otherUsers = otherScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.False(await VerifyAsync(otherUsers, user, token));

            await using var otherKeys = new ApiFactory(keysPath: Path.Combine(directory.FullName, "other"));
            using var isolatedScope = otherKeys.Services.CreateScope();
            var isolatedUsers = isolatedScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.False(await VerifyAsync(isolatedUsers, user, token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
