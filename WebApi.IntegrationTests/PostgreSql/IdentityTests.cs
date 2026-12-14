using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;
using Npgsql;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class IdentityTests(PostgreSqlFixture fixture)
{
    private static ApplicationUser NewUser()
    {
        var email = $"user-{Guid.NewGuid():N}@example.test";
        return new() { UserName = email, Email = email };
    }
    // Synthetic test input, never a development credential.
    private const string Password = "Test-only-Password42!";

    [Fact]
    public async Task ConfirmEmail_PersistsConfirmationAndStampRotationInvalidatesToken()
    {
        using var scope = fixture.Services.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        Assert.True((await manager.CreateAsync(user, Password)).Succeeded);
        try
        {
            Assert.False(await manager.IsEmailConfirmedAsync(user));
            var original = await manager.GenerateEmailConfirmationTokenAsync(user);
            Assert.True((await manager.UpdateSecurityStampAsync(user)).Succeeded);
            var rejected = await manager.ConfirmEmailAsync(user, original);
            Assert.False(rejected.Succeeded);
            Assert.Equal("InvalidToken", Assert.Single(rejected.Errors).Code);
            Assert.False(await manager.IsEmailConfirmedAsync(user));

            var current = await manager.GenerateEmailConfirmationTokenAsync(user);
            Assert.True((await manager.ConfirmEmailAsync(user, current)).Succeeded);

            using var readScope = fixture.Services.CreateScope();
            var reader = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var saved = await reader.FindByIdAsync(user.Id.ToString());
            Assert.NotNull(saved);
            Assert.True(await reader.IsEmailConfirmedAsync(saved));
        }
        finally
        {
            Assert.True((await manager.DeleteAsync(user)).Succeeded);
        }
    }

    [Fact]
    public async Task ConcurrentRegistrations_WithSameEmail_PersistOnlyOneUser()
    {
        var email = $"concurrent-{Guid.NewGuid():N}@example.test";
        var gate = new RegistrationGate();

        async Task<bool> RegisterAsync()
        {
            using var scope = fixture.Services.CreateScope();
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            // Both real validators must finish before either store inserts the user.
            manager.UserValidators.Add(gate);
            var user = NewUser();
            user.Email = email;
            try
            {
                var result = await manager.CreateAsync(user, Password);
                Assert.True(result.Succeeded);
                return true;
            }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "EmailIndex" })
            {
                return false;
            }
        }

        var results = await Task.WhenAll(RegisterAsync(), RegisterAsync());
        Assert.Single(results, succeeded => succeeded);
        Assert.Single(results, succeeded => !succeeded);
        using var readScope = fixture.Services.CreateScope();
        var users = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var db = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var persisted = await db.Users.SingleAsync(user => user.NormalizedEmail == users.NormalizeEmail(email),
            TestContext.Current.CancellationToken);
        Assert.True(await users.CheckPasswordAsync(persisted, Password));
        Assert.True((await users.DeleteAsync(persisted)).Succeeded);
    }

    private sealed class RegistrationGate : IUserValidator<ApplicationUser>
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;

        public async Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user)
        {
            if (Interlocked.Increment(ref _arrivals) == 2) _ready.TrySetResult();
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            return IdentityResult.Success;
        }
    }

    [Fact]
    public async Task DuplicateNormalizedEmail_IsRejectedByUserManager()
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        var duplicate = NewUser();
        duplicate.Email = user.Email!.ToUpperInvariant();
        var result = await users.CreateAsync(duplicate, Password);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == "DuplicateEmail");
        Assert.Null(await users.FindByIdAsync(duplicate.Id.ToString()));
        Assert.True((await users.DeleteAsync(user)).Succeeded);
    }

    [Fact]
    public async Task UniqueEmailIndex_RejectsWritesThatBypassUserValidation()
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        using var writeScope = fixture.Services.CreateScope();
        var db = writeScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var duplicate = NewUser();
        duplicate.Email = user.Email;
        duplicate.NormalizedEmail = user.NormalizedEmail;
        duplicate.NormalizedUserName = duplicate.UserName!.ToUpperInvariant();
        db.Users.Add(duplicate);
        var exception = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        var postgres = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
        Assert.Equal("EmailIndex", postgres.ConstraintName);
        Assert.True((await users.DeleteAsync(user)).Succeeded);
    }

    [Theory]
    [InlineData("o'connor+tag")]
    [InlineData("josé")]
    public async Task EmailBasedUserName_AllowsEmailCharacters(string localPart)
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var email = $"{localPart}-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser { UserName = email, Email = email };
        var result = await users.CreateAsync(user, "a long pass phrase without composition");
        Assert.True(result.Succeeded);
        Assert.NotNull(await users.FindByEmailAsync(email));
        Assert.True((await users.DeleteAsync(user)).Succeeded);
    }

    [Fact]
    public async Task MissingEmail_IsRejected()
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        user.Email = null;
        var result = await users.CreateAsync(user, Password);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == "InvalidEmail");
        Assert.Null(await users.FindByIdAsync(user.Id.ToString()));
    }

    [Fact]
    public async Task OverlongPassword_DoesNotPersistUser()
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        var result = await users.CreateAsync(user, new string('a', 129));
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == "PasswordTooLong");
        Assert.Null(await users.FindByIdAsync(user.Id.ToString()));
    }

    [Fact]
    public async Task CreateUser_PersistsGuidAndPasswordHash()
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);

        using var readScope = fixture.Services.CreateScope();
        var reader = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var saved = await reader.FindByIdAsync(user.Id.ToString());
        Assert.NotNull(saved);
        Assert.NotEqual(Guid.Empty, saved.Id);
        Assert.Equal(user.UserName!.ToUpperInvariant(), saved.NormalizedUserName);
        Assert.False(string.IsNullOrWhiteSpace(saved.PasswordHash));
        Assert.NotEqual(Password, saved.PasswordHash);
        Assert.True(await reader.CheckPasswordAsync(saved, Password));
        Assert.False(await reader.CheckPasswordAsync(saved, "Incorrect-password42!"));
        Assert.True((await reader.DeleteAsync(saved)).Succeeded);
    }

    [Fact]
    public async Task InvalidPassword_DoesNotPersistUser()
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        var result = await users.CreateAsync(user, "x");
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == "PasswordTooShort");
        Assert.Null(await users.FindByIdAsync(user.Id.ToString()));
    }

    [Fact]
    public async Task DuplicateNormalizedUserName_IsRejected()
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        var duplicate = NewUser();
        duplicate.UserName = user.UserName!.ToUpperInvariant();
        var result = await users.CreateAsync(duplicate, Password);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == "DuplicateUserName");
        Assert.Null(await users.FindByIdAsync(duplicate.Id.ToString()));
        Assert.True((await users.DeleteAsync(user)).Succeeded);
    }

    [Fact]
    public async Task RoleMembership_IsPersistedAndRemoved()
    {
        using var scope = fixture.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>();
        var user = NewUser();
        var role = new ApplicationRole { Name = $"role-{Guid.NewGuid():N}" };
        Assert.True((await roles.CreateAsync(role)).Succeeded);
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, role.Name)).Succeeded);

        using var readScope = fixture.Services.CreateScope();
        var db = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var membership = await db.UserRoles.SingleAsync(x => x.UserId == user.Id,
            TestContext.Current.CancellationToken);
        Assert.Equal(role.Id, membership.RoleId);
        Assert.NotEqual(Guid.Empty, role.Id);
        var reader = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var saved = (await reader.FindByIdAsync(user.Id.ToString()))!;
        Assert.True(await reader.IsInRoleAsync(saved, role.Name));
        Assert.True((await reader.RemoveFromRoleAsync(saved, role.Name)).Succeeded);
        Assert.False(await reader.IsInRoleAsync(saved, role.Name));
        Assert.True((await reader.DeleteAsync(saved)).Succeeded);
        // Clean up in the scope that removed membership; the original scope still tracks it.
        var roleReader = readScope.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>();
        var savedRole = (await roleReader.FindByIdAsync(role.Id.ToString()))!;
        Assert.True((await roleReader.DeleteAsync(savedRole)).Succeeded);
    }
}
