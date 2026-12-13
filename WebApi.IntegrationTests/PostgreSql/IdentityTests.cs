using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class IdentityTests(PostgreSqlFixture fixture)
{
    private static ApplicationUser NewUser() => new() { UserName = $"user-{Guid.NewGuid():N}" };
    // Synthetic test input, never a development credential.
    private const string Password = "Test-only-Password42!";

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
        var duplicate = new ApplicationUser { UserName = user.UserName!.ToUpperInvariant() };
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
