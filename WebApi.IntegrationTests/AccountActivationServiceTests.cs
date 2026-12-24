using System.Text;
using Application.Abstractions.Identity;
using Application.Users.ActivateAccount;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Persistence;
using Persistence.Identity;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests;

public sealed class AccountActivationServiceTests
{
    private const string Password = "  long private test phrase  ";
    private static string Encode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

    private static void AssertInvalid(Result result)
    {
        var validation = Assert.IsType<ValidationResult>(result);
        Assert.Equal(AccountActivationErrors.InvalidCode, Assert.Single(validation.Errors));
    }

    [Fact]
    public async Task MalformedCodes_AreRejectedBeforeDatabaseAccess()
    {
        await using var factory = new ApiFactory();
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IAccountActivationService>();
        using var other = factory.Services.CreateScope();
        Assert.Same(service, scope.ServiceProvider.GetRequiredService<IAccountActivationService>());
        Assert.NotSame(service, other.ServiceProvider.GetRequiredService<IAccountActivationService>());

        foreach (var code in new[] { "!", "A", "YQ==", "_w", Encode("invalid!"), Encode("YQ== "), new string('A', 4097) })
        {
            AssertInvalid(await service.ActivateAsync(Guid.NewGuid(), code, Password, TestContext.Current.CancellationToken));
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ActivateAsync(Guid.NewGuid(), "!", Password, new CancellationToken(true)));
    }

    [Fact]
    public async Task Mediator_RejectsReplayAndWritesOnlyOnce()
    {
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(UseControlledManager));
        using var scope = host.Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var manager = scope.ServiceProvider.GetRequiredService<ControlledManager>();
        var user = manager.Account;
        var token = await manager.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1");
        var code = Encode(token);
        var command = new ActivateAccountCommand(user.Id, code, Password);
        var cancellation = TestContext.Current.CancellationToken;

        AssertInvalid(await sender.Send(new ActivateAccountCommand(Guid.NewGuid(), code, Password), cancellation));
        var legacy = await manager.GenerateEmailConfirmationTokenAsync(user);
        AssertInvalid(await sender.Send(new ActivateAccountCommand(user.Id, Encode(legacy), Password), cancellation));
        var second = await manager.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1");
        var stamp = user.SecurityStamp;
        Assert.True((await sender.Send(command, cancellation)).IsSuccess);
        Assert.NotEqual(stamp, user.SecurityStamp);
        Assert.False(await manager.VerifyUserTokenAsync(user, TokenOptions.DefaultProvider,
            "IdentityApi.AccountActivation.v1", second));
        Assert.True(user.EmailConfirmed);
        Assert.Null(user.RegistrationExpiresAtUtc);
        Assert.True(await manager.CheckPasswordAsync(user, Password));
        AssertInvalid(await sender.Send(command, cancellation));

        Assert.Equal(1, manager.Writes);

        var logs = factory.Sink.Events;
        Assert.NotEmpty(logs);
        using var output = new StringWriter();
        var formatter = new CompactJsonFormatter();
        foreach (var entry in logs)
        {
            formatter.Format(entry, output);
        }

        Assert.False(output.ToString().Contains(code, StringComparison.Ordinal));
        Assert.False(output.ToString().Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidPasswordsLeaveTheLinkUsableAndNoPendingWrite()
    {
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(UseControlledManager));
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<ControlledManager>();
        var service = scope.ServiceProvider.GetRequiredService<IAccountActivationService>();
        var user = manager.Account;
        var code = Encode(await manager.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1"));
        var token = TestContext.Current.CancellationToken;
        foreach (var (password, error) in new (string?, string)[]
                 { (null, "PasswordRequired"), ("short", "PasswordTooShort"), (new string('a', 129), "PasswordTooLong") })
        {
            var result = await service.ActivateAsync(user.Id, code, password, token);
            Assert.Equal("Registration." + error, Assert.Single(Assert.IsType<ValidationResult>(result).Errors).Code);
            Assert.False(user.EmailConfirmed);
            Assert.Null(user.PasswordHash);
            Assert.NotNull(user.RegistrationExpiresAtUtc);
            Assert.Equal(0, manager.Writes);
        }
        Assert.True((await service.ActivateAsync(user.Id, code, Password, token)).IsSuccess);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("unmanaged")]
    [InlineData("legacy")]
    [InlineData("rotated")]
    public async Task IneligibleAccountsCannotActivate(string state)
    {
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(UseControlledManager));
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<ControlledManager>();
        var service = scope.ServiceProvider.GetRequiredService<IAccountActivationService>();
        var user = manager.Account;
        var code = Encode(await manager.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1"));
        switch (state)
        {
            case "expired": user.RegistrationExpiresAtUtc = DateTimeOffset.UtcNow; break;
            case "unmanaged": user.RegistrationExpiresAtUtc = null; break;
            case "legacy": user.PasswordHash = "existing"; break;
            case "rotated": user.SecurityStamp = Guid.NewGuid().ToString(); break;
        }
        AssertInvalid(await service.ActivateAsync(user.Id, code, "short", TestContext.Current.CancellationToken));
        Assert.Equal(0, manager.Writes);
    }

    [Fact]
    public async Task ExpiredToken_IsRejectedForPendingAccount()
    {
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(UseControlledManager));
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<ControlledManager>();
        var service = scope.ServiceProvider.GetRequiredService<IAccountActivationService>();
        var user = manager.Account;
        var code = Encode(await manager.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1"));
        scope.ServiceProvider.GetRequiredService<IOptions<DataProtectionTokenProviderOptions>>()
            .Value.TokenLifespan = TimeSpan.FromMinutes(-1);

        AssertInvalid(await service.ActivateAsync(user.Id, code, Password, TestContext.Current.CancellationToken));
        Assert.Equal(0, manager.Writes);
    }

    [Fact]
    public async Task StoreException_PropagatesWithoutLeavingAnUnconfirmedWriteQueued()
    {
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(UseControlledManager));
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<ControlledManager>();
        var service = scope.ServiceProvider.GetRequiredService<IAccountActivationService>();
        var code = Encode(await manager.GenerateUserTokenAsync(manager.Account, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1"));
        manager.WriteException = new DbUpdateException("synthetic store failure");

        var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.ActivateAsync(manager.Account.Id, code, Password, TestContext.Current.CancellationToken));

        Assert.Same(manager.WriteException, error);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(db.ChangeTracker.Entries<ApplicationUser>());
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("pending")]
    [InlineData("stampChanged")]
    [InlineData("emailChanged")]
    [InlineData("deleted")]
    [InlineData("unknownError")]
    public async Task FailedWrite_DetachesChangesAndRejectsStaleActivation(string scenario)
    {
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(UseControlledManager));
        using var scope = host.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<ControlledManager>();
        var user = manager.Account;
        var code = Encode(await manager.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1"));
        manager.WriteError = scenario == "unknownError" ? "InternalError" : "ConcurrencyFailure";
        manager.AfterConflict = scenario == "deleted" ? null : new ApplicationUser
        {
            RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1),
            Id = user.Id,
            Email = scenario == "emailChanged" ? "other@example.test" : user.Email,
            EmailConfirmed = scenario != "pending",
            SecurityStamp = scenario == "stampChanged" ? Guid.NewGuid().ToString() : user.SecurityStamp
        };

        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var role = new ApplicationRole();
        db.Attach(role);
        var service = scope.ServiceProvider.GetRequiredService<IAccountActivationService>();
        var result = await service.ActivateAsync(user.Id, code, Password, TestContext.Current.CancellationToken);

        if (scenario is "pending" or "unknownError")
        {
            Assert.Equal(AccountActivationErrors.Failed, result.Error);
        }
        else
        {
            AssertInvalid(result);
        }

        Assert.Equal(1, manager.Writes);
        Assert.Equal(EntityState.Detached, db.Entry(user).State);
        Assert.Equal(EntityState.Unchanged, db.Entry(role).State);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    internal static void UseControlledManager(IServiceCollection services)
    {
        services.AddScoped(_ => new ApplicationUser
        {
            Email = "user@example.test",
            RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1),
            SecurityStamp = Guid.NewGuid().ToString()
        });
        services.AddScoped<ControlledManager>();
        services.AddScoped<UserManager<ApplicationUser>>(sp => sp.GetRequiredService<ControlledManager>());
    }

    // Keep Identity's real token verification and AddPasswordAsync. Control only reads and writes.
    private sealed class ControlledManager(
        IUserStore<ApplicationUser> store, IOptions<IdentityOptions> options,
        IPasswordHasher<ApplicationUser> hasher, IEnumerable<IUserValidator<ApplicationUser>> validators,
        IEnumerable<IPasswordValidator<ApplicationUser>> passwords, ILookupNormalizer normalizer,
        IdentityErrorDescriber errors, IServiceProvider provider, ILogger<UserManager<ApplicationUser>> logger,
        ApplicationDbContext db, ApplicationUser account)
        : UserManager<ApplicationUser>(store, options, hasher, validators, passwords, normalizer, errors, provider, logger)
    {
        public ApplicationUser Account { get; } = account;

        public int Writes { get; private set; }
        public Exception? WriteException { get; set; }
        public string? WriteError { get; set; }
        public ApplicationUser? AfterConflict { get; set; }

        public override Task<ApplicationUser?> FindByIdAsync(string userId)
        {
            var user = WriteError != null && Writes > 0 ? AfterConflict : Account;
            return Task.FromResult(user?.Id.ToString() == userId ? user : null);
        }

        protected override Task<IdentityResult> UpdateUserAsync(ApplicationUser user)
        {
            Writes++;
            if (WriteException is not null)
            {
                db.Update(user);
                throw WriteException;
            }

            if (WriteError is null)
            {
                return Task.FromResult(IdentityResult.Success);
            }

            db.Update(user);
            var error = new IdentityError { Code = WriteError, Description = "private details" };
            return Task.FromResult(IdentityResult.Failed(error));
        }
    }
}
