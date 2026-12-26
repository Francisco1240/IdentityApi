using Application.Abstractions.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;
using Application.Abstractions.Identity;

namespace WebApi.IntegrationTests;

public sealed class IdentityCompositionTests
{
    private static ServiceProvider CreateProvider()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["DbProvider"] = "postgresql",
                ["ConnectionStrings:Database"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused"
            }).Build();
        return new ServiceCollection().AddLogging().AddPersistence(configuration)
            .AddScoped<IConfirmationEmailSender, RecordingEmailSender>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Fact]
    public void Registration_ResolvesScopedManagersAndStoresWithoutConnecting()
    {
        using var provider = CreateProvider();
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        var users = first.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True(users.SupportsUserPassword);
        Assert.True(users.SupportsUserRole);
        Assert.Same(users, first.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        Assert.NotSame(users, second.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        Assert.NotNull(first.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>());
        Assert.NotNull(first.ServiceProvider.GetRequiredService<IUserStore<ApplicationUser>>());
        Assert.NotNull(first.ServiceProvider.GetRequiredService<IRoleStore<ApplicationRole>>());
        Assert.NotSame(first.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
            second.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        var registration = first.ServiceProvider.GetRequiredService<IUserRegistrationService>();
        Assert.Same(registration, first.ServiceProvider.GetRequiredService<IUserRegistrationService>());
        Assert.NotSame(registration, second.ServiceProvider.GetRequiredService<IUserRegistrationService>());
    }

    [Fact]
    public void Model_UsesGuidKeysAndMatchesMigrationSnapshot()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        foreach (var type in new[] { typeof(ApplicationUser), typeof(ApplicationRole) })
        {
            var entity = db.Model.FindEntityType(type)!;
            var key = Assert.Single(entity.FindPrimaryKey()!.Properties);
            Assert.Equal(typeof(Guid), key.ClrType);
            Assert.Equal("uuid", key.GetColumnType());
        }
        Assert.NotEqual(Guid.Empty, new ApplicationUser().Id);
        Assert.NotEqual(Guid.Empty, new ApplicationRole().Id);
        Assert.False(db.Database.HasPendingModelChanges());
        var emailIndex = Assert.Single(db.Model.FindEntityType(typeof(ApplicationUser))!.GetIndexes(),
            index => index.Properties.Count == 1 && index.Properties[0].Name == "NormalizedEmail");
        Assert.True(emailIndex.IsUnique);
    }

    [Fact]
    public void ActivationJobs_OnlyPersistSchedulingMetadataAndEnforceOneActiveJob()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var job = db.Model.GetEntityTypes().Single(e => e.GetTableName() == "ConfirmationEmailJobs");
        Assert.Equal(new[] { "AttemptCount", "CompletedAtUtc", "CreatedAtUtc", "CredentialVersion", "ExpiresAtUtc", "FailureCode", "Id", "LockId",
                "LockedUntilUtc", "NextAttemptAtUtc", "ProtectedRecipient", "Purpose", "RelatedRequestId", "Status", "UserId" },
            job.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal));
        var fk = Assert.Single(job.GetForeignKeys());
        Assert.Equal(typeof(ApplicationUser), fk.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Cascade, fk.DeleteBehavior);
        var index = Assert.Single(job.GetIndexes(), i => i.GetDatabaseName() == "UX_ConfirmationEmailJobs_ActiveUser");
        Assert.True(index.IsUnique);
        Assert.Equal(["UserId", "Purpose"], index.Properties.Select(p => p.Name));
        Assert.Equal("\"Status\" IN (0, 1) AND \"Purpose\" IN (0, 1)", index.GetFilter());
    }

    [Fact]
    public void AttemptHistory_IsIndependentAndIndexedByRecipientTimeAndJob()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var model = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Model;
        var attempts = model.GetEntityTypes().Single(e => e.GetTableName() == "ConfirmationEmailAttempts");
        Assert.Empty(attempts.GetForeignKeys());
        Assert.Equal(new[] { "CompletedAtUtc", "Id", "JobId", "Outcome", "Purpose", "RecipientKey", "StartedAtUtc" },
            attempts.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "JobId,StartedAtUtc", "RecipientKey,StartedAtUtc", "StartedAtUtc" },
            attempts.GetIndexes().Select(i => string.Join(",", i.Properties.Select(p => p.Name))).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(14, false, "PasswordTooShort")]
    [InlineData(15, true, null)]
    [InlineData(128, true, null)]
    [InlineData(129, false, "PasswordTooLong")]
    public async Task PasswordPolicy_EnforcesUnicodeLengthBoundaries(int length, bool valid, string? code)
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        // A supplementary-plane character uses two UTF-16 units but counts as one character.
        foreach (var character in new[] { "a", "\U0001F680" })
        {
            var password = string.Concat(Enumerable.Repeat(character, length));
            var validator = Assert.Single(manager.PasswordValidators);
            var result = await validator.ValidateAsync(manager, new ApplicationUser(), password);
            Assert.Equal(valid, result.Succeeded);
            if (!valid) Assert.Equal(code, Assert.Single(result.Errors).Code);
        }
    }

    [Theory]
    [InlineData("               ")]
    [InlineData("a long pass phrase with spaces")]
    [InlineData("contraseña larga 日本語 con espacios")]
    public async Task PasswordPolicy_AllowsSpacesAndUnicodeWithoutComposition(string password)
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser();
        Assert.True((await Assert.Single(manager.PasswordValidators).ValidateAsync(manager, user, password)).Succeeded);
        Assert.IsType<PasswordHasher<ApplicationUser>>(manager.PasswordHasher);
        var hash = manager.PasswordHasher.HashPassword(user, password);
        Assert.Equal(PasswordVerificationResult.Success, manager.PasswordHasher.VerifyHashedPassword(user, hash, password));
        Assert.Equal(PasswordVerificationResult.Failed, manager.PasswordHasher.VerifyHashedPassword(user, hash, password + "x"));
    }

    [Fact]
    public void UserPolicy_RequiresUniqueEmailWithoutUsernameWhitelist()
    {
        using var provider = CreateProvider();
        using var scope = provider.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True(manager.Options.User.RequireUniqueEmail);
        Assert.Empty(manager.Options.User.AllowedUserNameCharacters);
        Assert.False(manager.Options.Password.RequireDigit);
        Assert.False(manager.Options.Password.RequireLowercase);
        Assert.False(manager.Options.Password.RequireUppercase);
        Assert.False(manager.Options.Password.RequireNonAlphanumeric);
        Assert.Equal(0, manager.Options.Password.RequiredUniqueChars);
    }
}
