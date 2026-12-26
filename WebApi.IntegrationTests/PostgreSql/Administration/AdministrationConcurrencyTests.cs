using WebApi.IntegrationTests.Observability;
using Application.Administration;
using Domain.Shared;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class AdministrationConcurrencyTests(PostgreSqlFixture fixture) : AdministrationTest(fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConcurrentRoleCreation_AfterValidation_TranslatesUniqueViolation()
    {
        using var writer = Services.CreateScope();
        using var competing = Services.CreateScope();
        // Two guarded operations now serialize. Simulate a separate Identity writer
        // after validation to retain coverage of the database uniqueness constraint.
        var gate = new ValidationGate();
        writer.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>().RoleValidators.Add(gate);
        using var measurements = new ActivationMeasurements();
        var pending = writer.ServiceProvider.GetRequiredService<ISender>()
            .Send(new CreateRoleCommand("Reader"), Token).AsTask();
        var winner = new ApplicationRole { Name = "READER" };
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            Assert.True((await competing.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>()
                .CreateAsync(winner)).Succeeded);
        }
        finally { gate.Release.TrySetResult(); }
        Assert.Equal(AdministrationErrors.DuplicateName, (await pending).Error);
        Assert.True(measurements.Security("admin.lock.wait") >= 0);
        Assert.True(measurements.Security("admin.lock.held") > 0);
        Assert.Empty(writer.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries<ApplicationRole>());
        using var read = Services.CreateScope();
        var roles = await read.ServiceProvider.GetRequiredService<ISender>().Send(new GetRolesQuery(), Token);
        Assert.Equal(winner.Id, Assert.Single(roles.Value.Items, r => r.Id != ProtectedRoles.Admin).Id);
    }

    [Fact]
    public async Task SimultaneousRenames_OnlyOneVersionWins()
    {
        using var setup = Services.CreateScope();
        var (_, id) = await SeedAsync(setup);
        await MatchAsync(id);
        async Task<Result> Rename(string name)
        {
            using var scope = Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RenameRoleCommand(id, name), Token);
        }
        var results = await Task.WhenAll(Rename("first"), Rename("second"));
        Assert.Single(results, r => r.IsSuccess);
        Assert.Equal(AdministrationErrors.Stale, Assert.Single(results, r => r.IsFailure).Error);
        var role = await setup.ServiceProvider.GetRequiredService<ISender>().Send(new GetRoleByIdQuery(id), Token);
        Assert.Equal(results[0].IsSuccess ? "first" : "second", role.Value.Name);
    }

    [Fact]
    public async Task ConcurrentDeleteAndRename_OnlyOneCanUseTheOriginalVersion()
    {
        using var setup = Services.CreateScope();
        var (_, id) = await SeedAsync(setup);
        await MatchAsync(id);
        using var worker = Services.CreateScope();
        var sender = setup.ServiceProvider.GetRequiredService<ISender>();
        var rename = worker.ServiceProvider.GetRequiredService<ISender>()
            .Send(new RenameRoleCommand(id, "updated"), Token).AsTask();
        var delete = sender.Send(new DeleteRoleCommand(id), Token).AsTask();
        await Task.WhenAll(rename, delete);
        var role = await sender.Send(new GetRoleByIdQuery(id), Token);
        if ((await delete).IsSuccess)
        {
            Assert.Equal(AdministrationErrors.RoleMissing, (await rename).Error);
            Assert.Equal(AdministrationErrors.RoleMissing, role.Error);
        }
        else
        {
            Assert.Equal(AdministrationErrors.Stale, (await delete).Error);
            Assert.True((await rename).IsSuccess);
            Assert.Equal("updated", role.Value.Name);
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("assign")]
    [InlineData("rename")]
    [InlineData("revoke")]
    [InlineData("double-revoke")]
    public async Task InFlightMembership_SerializesCompetingOperations(string operation)
    {
        using var setup = Services.CreateScope();
        var (user, role) = await SeedAsync(setup);
        await MatchAsync(role);
        using var first = Services.CreateScope();
        using var second = Services.CreateScope();
        var gate = new ValidationGate();
        first.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().UserValidators.Add(gate);
        var waiting = second.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await waiting.Database.OpenConnectionAsync(Token);
        var pid = ((NpgsqlConnection)waiting.Database.GetDbConnection()).ProcessID;

        var assign = new AssignRoleCommand(user, role);
        var revoke = new RevokeRoleCommand(user, role);
        var sender1 = first.ServiceProvider.GetRequiredService<ISender>();
        if (operation == "double-revoke")
            Assert.True((await setup.ServiceProvider.GetRequiredService<ISender>().Send(assign, Token)).IsSuccess);
        var writer = operation == "double-revoke" ? sender1.Send(revoke, Token).AsTask() : sender1.Send(assign, Token).AsTask();
        var observer = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Task<Result> competitor;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            var sender = second.ServiceProvider.GetRequiredService<ISender>();
            competitor = operation switch
            {
                "delete" => sender.Send(new DeleteRoleCommand(role), Token).AsTask(),
                "rename" => sender.Send(new RenameRoleCommand(role, "renamed"), Token).AsTask(),
                "assign" => sender.Send(assign, Token).AsTask(),
                _ => sender.Send(revoke, Token).AsTask()
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (!await observer.Database.SqlQuery<bool>(
                $"""SELECT cardinality(pg_blocking_pids({pid})) > 0 AS "Value" """).SingleAsync(timeout.Token))
            {
                Assert.False(competitor.IsCompleted);
                await Task.Yield();
            }
        }
        finally
        {
            gate.Release.TrySetResult();
            await writer;
        }

        Assert.True((await writer).IsSuccess);
        var result = await competitor;
        if (operation == "delete")
            Assert.Equal(AdministrationErrors.RoleInUse, result.Error);
        else
            Assert.True(result.IsSuccess);
        if (operation is "revoke" or "double-revoke")
        {
            Assert.False(await observer.UserRoles.AnyAsync(m => m.UserId == user, Token));
            return;
        }
        if (operation == "rename")
            Assert.Equal("renamed", await observer.Roles.Where(r => r.Id == role).Select(r => r.Name).SingleAsync(Token));
        var link = await observer.UserRoles.SingleAsync(m => m.UserId == user, Token);
        Assert.Equal((user, role), (link.UserId, link.RoleId));
    }

    [Fact]
    public async Task DeferredFailure_RollsBackMembershipAndStamp_AndLeavesScopeUsable()
    {
        using var setup = Services.CreateScope();
        var (user, role) = await SeedAsync(setup);
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Task<string?> Stamp() => db.Users.Where(u => u.Id == user).Select(u => u.ConcurrencyStamp).SingleAsync(Token);
        var before = await Stamp();
        using var worker = Services.CreateScope();
        var sender = worker.ServiceProvider.GetRequiredService<ISender>();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_membership() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'synthetic-private-value'; END; $$;
            CREATE CONSTRAINT TRIGGER reject_membership AFTER INSERT ON "AspNetUserRoles"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION reject_membership();
            """, Token);
        try
        {
            var failed = await sender.Send(new AssignRoleCommand(user, role), Token);
            Assert.Equal(AdministrationErrors.Failed, failed.Error);
            Assert.False(worker.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.HasChanges());
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP FUNCTION reject_membership() CASCADE", CancellationToken.None);
        }

        Assert.True((await sender.Send(new CreateRoleCommand("unrelated"), Token)).IsSuccess);
        Assert.False(await db.UserRoles.AnyAsync(m => m.UserId == user, Token));
        Assert.Equal(before, await Stamp());
        Assert.True((await sender.Send(new AssignRoleCommand(user, role), Token)).IsSuccess);
        Assert.NotEqual(before, await Stamp());
    }

    private static async Task<(Guid User, Guid Role)> SeedAsync(IServiceScope setup)
    {
        var user = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, "test@example.test");
        var role = await setup.ServiceProvider.GetRequiredService<ISender>().Send(new CreateRoleCommand("reader"), Token);
        return (user, role.Value.Id);
    }

    private sealed class ValidationGate : IRoleValidator<ApplicationRole>, IUserValidator<ApplicationUser>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IdentityResult> ValidateAsync(RoleManager<ApplicationRole> manager, ApplicationRole role) => WaitAsync();
        public Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user) => WaitAsync();

        private async Task<IdentityResult> WaitAsync()
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
            return IdentityResult.Success;
        }
    }
}
