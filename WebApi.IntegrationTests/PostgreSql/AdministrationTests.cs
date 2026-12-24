using Application.Administration;
using Application.Users.RegisterUser;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class AdministrationTests(PostgreSqlFixture fixture) : AdministrationTest(fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static async Task<Guid> CreateActiveAsync(IServiceProvider services, string email)
    {
        var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
        var manager = services.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True((await manager.CreateAsync(user, "Synthetic test password 42")).Succeeded);
        return user.Id;
    }

    [Fact]
    public async Task UserReadAlone_CannotReadRoleDetailsOrMembers()
    {
        RestrictToUserRead();
        using var scope = Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var user = Assert.Single((await sender.Send(new GetUsersQuery(), Token)).Value.Items);
        Assert.Equal(Error.Forbidden, (await sender.Send(new GetUserByIdQuery(user.Id), Token)).Error);
        Assert.Equal(Error.Forbidden, (await sender.Send(new GetUsersByRoleQuery(ProtectedRoles.Admin), Token)).Error);
        Assert.Equal(Error.Forbidden, (await sender.Send(new GetRolesQuery(), Token)).Error);
    }

    [Fact]
    public async Task Roles_NormalizeNames_PageInOrder_AndRefuseToDeleteClaims()
    {
        using var scope = Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var first = (await sender.Send(new CreateRoleCommand("  Readers  "), Token)).Value;
        Assert.NotEqual(Guid.Empty, first.Id);
        Assert.Equal("Readers", first.Name);
        var second = (await sender.Send(new CreateRoleCommand("authors"), Token)).Value;
        Assert.Equal(AdministrationErrors.DuplicateName,
            (await sender.Send(new CreateRoleCommand("READERS"), Token)).Error);
        await MatchAsync(first.Id);
        // Invalid UTF-16 reaches Identity normalization only after authorization.
        Assert.Equal(AdministrationErrors.InvalidName, Assert.Single(Assert.IsAssignableFrom<IValidationResult>(
            await sender.Send(new CreateRoleCommand("\ud800"), Token)).Errors));
        Assert.Equal(AdministrationErrors.InvalidName, Assert.Single(Assert.IsAssignableFrom<IValidationResult>(
            await sender.Send(new RenameRoleCommand(first.Id, "\ud800"), Token)).Errors));
        Assert.Equal(AdministrationErrors.DuplicateName,
            (await sender.Send(new RenameRoleCommand(first.Id, "AUTHORS"), Token)).Error);
        Assert.False(db.ChangeTracker.HasChanges());
        // Identity's duplicate validator can track an existing role. Isolate the query context.
        using var read = Services.CreateScope();
        var query = read.ServiceProvider.GetRequiredService<ISender>();
        var detail = (await query.Send(new GetRoleByIdQuery(first.Id), Token)).Value;
        Assert.Equal((first.Id, first.Name), (detail.Id, detail.Name));
        Assert.NotNull(detail.ETag);
        var page = (await query.Send(new GetRolesQuery(1, 1), Token)).Value;
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(second, Assert.Single(page.Items));
        Assert.Equal(first, Assert.Single((await query.Send(new GetRolesQuery(3, 1), Token)).Value.Items));
        Assert.Empty(read.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries());

        // Same normalized name forces Identity to resolve the role already locked for the ETag.
        Assert.True((await sender.Send(new RenameRoleCommand(first.Id, "READERS"), Token)).IsSuccess);
        await MatchAsync(first.Id);
        Assert.True((await sender.Send(new RenameRoleCommand(first.Id, " Editors "), Token)).IsSuccess);
        Assert.Equal("Editors", (await sender.Send(new GetRoleByIdQuery(first.Id), Token)).Value.Name);
        db.RoleClaims.Add(new IdentityRoleClaim<Guid> { RoleId = first.Id, ClaimType = "test", ClaimValue = "read" });
        await db.SaveChangesAsync(Token);
        await MatchAsync(first.Id);
        Assert.Equal(AdministrationErrors.RoleInUse, (await sender.Send(new DeleteRoleCommand(first.Id), Token)).Error);
        Assert.True(await db.RoleClaims.AnyAsync(c => c.RoleId == first.Id, Token));
        await MatchAsync(second.Id);
        Assert.True((await sender.Send(new DeleteRoleCommand(second.Id), Token)).IsSuccess);
        Assert.Equal(AdministrationErrors.RoleMissing, (await sender.Send(new GetRoleByIdQuery(second.Id), Token)).Error);
        Assert.Equal(AdministrationErrors.RoleMissing, (await sender.Send(new GetUsersByRoleQuery(second.Id), Token)).Error);
    }

    [Fact]
    public async Task Membership_RequiresActivation_IsIdempotent_AndSurvivesRename()
    {
        using var setup = Services.CreateScope();
        var initial = setup.ServiceProvider.GetRequiredService<ISender>();
        var role = (await initial.Send(new CreateRoleCommand("reader"), Token)).Value;
        var pending = (await initial.Send(new RegisterUserCommand("z@example.test"), Token)).Value.UserId;
        var user = await CreateActiveAsync(setup.ServiceProvider, "b@example.test");
        var other = await CreateActiveAsync(setup.ServiceProvider, "a@example.test");

        using var scope = Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var page = (await sender.Send(new GetUsersQuery(2, 3), Token)).Value;
        Assert.Equal(4, page.TotalCount);
        Assert.Equal(RegistrationState.Pending, Assert.Single(page.Items).State);
        Assert.Empty((await sender.Send(new GetUsersQuery(3, 2), Token)).Value.Items);
        Assert.Equal(AdministrationErrors.InactiveUser,
            (await sender.Send(new AssignRoleCommand(pending, role.Id), Token)).Error);
        Assert.Equal(AdministrationErrors.UserMissing,
            (await sender.Send(new AssignRoleCommand(Guid.NewGuid(), role.Id), Token)).Error);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.True((await sender.Send(new AssignRoleCommand(user, role.Id), Token)).IsSuccess);
        var stamp = await db.Users.Where(u => u.Id == user).Select(u => u.ConcurrencyStamp).SingleAsync(Token);
        Assert.True((await sender.Send(new AssignRoleCommand(user, role.Id), Token)).IsSuccess);
        Assert.Equal(stamp, await db.Users.Where(u => u.Id == user).Select(u => u.ConcurrencyStamp).SingleAsync(Token));
        Assert.True((await sender.Send(new AssignRoleCommand(other, role.Id), Token)).IsSuccess);
        await MatchAsync(role.Id);
        Assert.True((await sender.Send(new RenameRoleCommand(role.Id, "writer"), Token)).IsSuccess);
        await MatchAsync(role.Id);
        Assert.Equal(AdministrationErrors.RoleInUse, (await sender.Send(new DeleteRoleCommand(role.Id), Token)).Error);

        using var read = Services.CreateScope();
        var query = read.ServiceProvider.GetRequiredService<ISender>();
        var detail = (await query.Send(new GetUserByIdQuery(user), Token)).Value;
        Assert.Equal(RegistrationState.Active, detail.User.State);
        Assert.Equal(new RoleDto(role.Id, "writer"), Assert.Single(detail.Roles));
        var members = (await query.Send(new GetUsersByRoleQuery(role.Id, 2, 1), Token)).Value;
        Assert.Equal(2, members.TotalCount);
        Assert.Equal(user, Assert.Single(members.Items).Id);
        Assert.Empty(read.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries());
        Assert.True((await sender.Send(new RevokeRoleCommand(user, role.Id), Token)).IsSuccess);
        Assert.True((await sender.Send(new RevokeRoleCommand(user, role.Id), Token)).IsSuccess);
        Assert.Empty((await query.Send(new GetUserByIdQuery(user), Token)).Value.Roles);
        Assert.Equal(other, Assert.Single((await query.Send(new GetUsersByRoleQuery(role.Id), Token)).Value.Items).Id);
    }
}
