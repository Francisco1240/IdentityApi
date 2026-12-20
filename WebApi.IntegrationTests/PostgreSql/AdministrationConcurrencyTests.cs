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
public sealed class AdministrationConcurrencyTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConcurrentRoleCreation_AfterBothValidations_TranslatesUniqueViolation()
    {
        var gate = new RoleGate();
        async Task<Result<RoleDto>> CreateAsync(string name)
        {
            using var scope = Api.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>().RoleValidators.Add(gate);
            var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new CreateRoleCommand(name), Token);
            Assert.Empty(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries());
            return result;
        }

        var results = await Task.WhenAll(CreateAsync("Reader"), CreateAsync("READER"));
        var winner = Assert.Single(results, r => r.IsSuccess);
        Assert.Equal(AdministrationErrors.DuplicateName, Assert.Single(results, r => r.IsFailure).Error);
        using var read = Api.Services.CreateScope();
        var roles = await read.ServiceProvider.GetRequiredService<ISender>().Send(new GetRolesQuery(), Token);
        Assert.Equal(winner.Value, Assert.Single(roles.Value.Items));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InFlightAssignment_SerializesDeletionAndDuplicateAssignment(bool delete)
    {
        using var setup = Api.Services.CreateScope();
        var (user, role) = await SeedAsync(setup);
        using var first = Api.Services.CreateScope();
        using var second = Api.Services.CreateScope();
        var gate = new UserGate();
        first.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().UserValidators.Add(gate);
        var waiting = second.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await waiting.Database.OpenConnectionAsync(Token);
        var pid = ((NpgsqlConnection)waiting.Database.GetDbConnection()).ProcessID;

        var assign = new AssignRoleCommand(user, role);
        var writer = first.ServiceProvider.GetRequiredService<ISender>().Send(assign, Token).AsTask();
        var observer = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Task<Result> competitor;
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            var sender = second.ServiceProvider.GetRequiredService<ISender>();
            competitor = delete ? sender.Send(new DeleteRoleCommand(role), Token).AsTask()
                                : sender.Send(assign, Token).AsTask();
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
        if (delete)
            Assert.Equal(AdministrationErrors.RoleInUse, result.Error);
        else
            Assert.True(result.IsSuccess);
        var link = await observer.UserRoles.SingleAsync(Token);
        Assert.Equal((user, role), (link.UserId, link.RoleId));
    }

    [Fact]
    public async Task DeferredFailure_RollsBackMembershipAndStamp_AndLeavesScopeUsable()
    {
        using var setup = Api.Services.CreateScope();
        var (user, role) = await SeedAsync(setup);
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Task<string?> Stamp() => db.Users.Where(u => u.Id == user).Select(u => u.ConcurrencyStamp).SingleAsync(Token);
        var before = await Stamp();
        using var worker = Api.Services.CreateScope();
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
        Assert.False(await db.UserRoles.AnyAsync(Token));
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

    private sealed class RoleGate : IRoleValidator<ApplicationRole>
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public async Task<IdentityResult> ValidateAsync(RoleManager<ApplicationRole> manager, ApplicationRole role)
        {
            if (Interlocked.Increment(ref arrivals) == 2) ready.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), Token);
            return IdentityResult.Success;
        }
    }

    private sealed class UserGate : IUserValidator<ApplicationUser>
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
            return IdentityResult.Success;
        }
    }
}
