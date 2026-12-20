using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;
using Npgsql;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class IdentityTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    private static ApplicationUser NewUser()
    {
        var email = $"user-{Guid.NewGuid():N}@example.test";
        return new() { UserName = email, Email = email };
    }
    // Synthetic test input, never a development credential.
    private const string Password = "Test-only-Password42!";


    [Fact]
    public async Task ConcurrentRegistrations_WithSameEmail_PersistOnlyOneUser()
    {
        var email = $"concurrent-{Guid.NewGuid():N}@example.test";
        var gate = new RegistrationGate();

        async Task<bool> RegisterAsync()
        {
            using var scope = Api.Services.CreateScope();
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
        using var readScope = Api.Services.CreateScope();
        var users = readScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var db = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var persisted = await db.Users.SingleAsync(user => user.NormalizedEmail == users.NormalizeEmail(email),
            TestContext.Current.CancellationToken);
        Assert.True(await users.CheckPasswordAsync(persisted, Password));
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

    [Theory]
    [InlineData(true, "DuplicateEmail")]
    [InlineData(false, "DuplicateUserName")]
    public async Task NormalizedDuplicates_AreRejectedBeforeInsert(bool duplicateEmail, string expectedCode)
    {
        using var scope = Api.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        Assert.True((await users.CreateAsync(user)).Succeeded);
        var duplicate = NewUser();
        if (duplicateEmail)
            duplicate.Email = user.Email!.ToUpperInvariant();
        else
            duplicate.UserName = user.UserName!.ToUpperInvariant();

        var result = await users.CreateAsync(duplicate);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == expectedCode);
        Assert.Null(await users.FindByIdAsync(duplicate.Id.ToString()));
    }

    [Fact]
    public async Task UniqueEmailIndex_RejectsWritesThatBypassUserValidation()
    {
        using var scope = Api.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        Assert.True((await users.CreateAsync(user)).Succeeded);
        using var writeScope = Api.Services.CreateScope();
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
    }

    [Theory]
    [InlineData("o'connor+tag")]
    [InlineData("josé")]
    public async Task EmailBasedUserName_AllowsEmailCharacters(string localPart)
    {
        using var scope = Api.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var email = $"{localPart}-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser { UserName = email, Email = email };
        var result = await users.CreateAsync(user, "a long pass phrase without composition");
        Assert.True(result.Succeeded);
        Assert.NotNull(await users.FindByEmailAsync(email));
    }

    [Fact]
    public async Task MissingEmail_IsRejected()
    {
        using var scope = Api.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        user.Email = null;
        var result = await users.CreateAsync(user, Password);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == "InvalidEmail");
        Assert.Null(await users.FindByIdAsync(user.Id.ToString()));
    }

    [Theory]
    [InlineData(1, "PasswordTooShort")]
    [InlineData(129, "PasswordTooLong")]
    public async Task InvalidPassword_DoesNotPersistUser(int length, string expectedCode)
    {
        using var scope = Api.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = NewUser();
        var result = await users.CreateAsync(user, new string('a', length));
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == expectedCode);
        Assert.Null(await users.FindByIdAsync(user.Id.ToString()));
    }

    [Fact]
    public async Task RoleMembership_IsPersistedAndRemoved()
    {
        using var scope = Api.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>();
        var user = NewUser();
        var role = new ApplicationRole { Name = $"role-{Guid.NewGuid():N}" };
        Assert.True((await roles.CreateAsync(role)).Succeeded);
        Assert.True((await users.CreateAsync(user)).Succeeded);
        Assert.True((await users.AddToRoleAsync(user, role.Name)).Succeeded);

        using var readScope = Api.Services.CreateScope();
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
    }
}
