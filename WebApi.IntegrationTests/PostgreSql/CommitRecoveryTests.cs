using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Persistence;
using Persistence.Email;
using Persistence.Identity;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class CommitRecoveryTests(PostgreSqlFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);
    private const string Password = "synthetic recovery password 72!";
    private readonly string email = $"commit-{Guid.NewGuid():N}@example.test";

    private enum Status : short { Pending, Processing, Sent, Failed, Cancelled }
    private sealed record Job(Guid Id, Status Status, DateTimeOffset RegistrationExpiresAtUtc,
        short AttemptCount, Guid? LockId, DateTimeOffset? CompletedAtUtc);
    private sealed record Attempt(Guid Id, Outcome? Outcome, DateTimeOffset? CompletedAtUtc);

    private IQueryable<Job> Jobs(ApplicationDbContext read, string? address = null) => read.Database.SqlQuery<Job>($"""
        SELECT j."Id", j."Status", j."RegistrationExpiresAtUtc", j."AttemptCount", j."LockId", j."CompletedAtUtc"
        FROM "ConfirmationEmailJobs" j JOIN "AspNetUsers" u ON j."UserId" = u."Id" WHERE u."Email" = {address ?? email}
        """);

    public enum Step { Register, Renew, Activate, Authorize, Complete }

    [Theory]
    [InlineData(Step.Register, false)]
    [InlineData(Step.Register, true)]
    [InlineData(Step.Renew, false)]
    [InlineData(Step.Renew, true)]
    [InlineData(Step.Activate, false)]
    [InlineData(Step.Activate, true)]
    [InlineData(Step.Authorize, false)]
    [InlineData(Step.Authorize, true)]
    [InlineData(Step.Complete, false)]
    [InlineData(Step.Complete, true)]
    public async Task DisconnectAtCommit_ReconcilesUsingIndependentConnection(Step step, bool lostReply)
    {
        using var observer = fixture.Services.CreateScope();
        var read = observer.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await read.Database.OpenConnectionAsync(Token);
        try
        {
            var code = step == Step.Register ? null : await PrepareAsync(step, email);
            var before = await read.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Email == email, Token);
            var jobs = Jobs(read);
            var previous = await jobs.SingleOrDefaultAsync(Token);
            using (var request = fixture.Services.CreateScope())
            {
                var services = request.ServiceProvider;
                var db = services.GetRequiredService<ApplicationDbContext>();
                async Task InterruptAsync()
                {
                    if (step is Step.Register or Step.Renew)
                    {
                        var result = await services.GetRequiredService<IUserRegistrationService>().RegisterAsync(email, Token);
                        Assert.Equal(ConfirmationEmailErrors.SchedulingUnavailable, result.Error);
                        return;
                    }

                    var error = await Record.ExceptionAsync(async () =>
                    {
                        if (step == Step.Activate)
                            await services.GetRequiredService<IAccountActivationService>()
                                .ActivateAsync(before!.Id, code!, Password, Token);
                        else
                            await services.GetRequiredService<ConfirmationEmailJobProcessor>().ProcessNextAsync(Lease, Token);
                    });
                    AssertDatabaseFailure(error);
                }

                if (lostReply)
                {
                    // The worker commits its claim first, then authorization, then completion.
                    var commit = step switch { Step.Activate => 0, Step.Authorize => 2, Step.Complete => 3, _ => 1 };
                    await LostCommitReply.RunAsync(db, commit, InterruptAsync, Token);
                }
                else
                    await TerminateBeforeCommitAsync(read, db, step, InterruptAsync);

                Assert.Equal(step == Step.Complete ? 1 : 0, Sender(services).Messages.Count);
            }

            var after = await read.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Email == email, Token);
            if (step == Step.Register && !lostReply)
            {
                Assert.Null(after);
                Assert.Empty(await jobs.ToListAsync(Token));
                return;
            }

            Assert.NotNull(after);
            if (before != null)
            {
                Assert.Equal(before.Id, after.Id);
                if (lostReply && step is Step.Renew or Step.Activate)
                {
                    Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
                    Assert.NotEqual(before.ConcurrencyStamp, after.ConcurrencyStamp);
                }
                else
                {
                    Assert.Equal(before.SecurityStamp, after.SecurityStamp);
                    Assert.Equal(before.ConcurrencyStamp, after.ConcurrencyStamp);
                    Assert.Equal(before.RegistrationExpiresAtUtc, after.RegistrationExpiresAtUtc);
                }
            }

            Assert.Equal(step == Step.Activate && lostReply, after.EmailConfirmed);
            if (after.EmailConfirmed)
            {
                Assert.Null(after.RegistrationExpiresAtUtc);
                Assert.True(await observer.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
                    .CheckPasswordAsync(after, Password));
            }
            else
            {
                Assert.Null(after.PasswordHash);
                Assert.Equal(step != Step.Renew || lostReply, after.RegistrationExpiresAtUtc > DateTimeOffset.UtcNow);
            }

            var all = await jobs.ToListAsync(Token);
            if (step == Step.Renew && lostReply)
            {
                var old = Assert.Single(all, j => j.Id == previous!.Id);
                Assert.Equal(Status.Cancelled, old.Status);
                Assert.NotNull(old.CompletedAtUtc);
                all.Remove(old);
            }
            var job = Assert.Single(all);
            if (previous != null && !(step == Step.Renew && lostReply))
                Assert.Equal(previous.Id, job.Id);
            if (step is Step.Register or Step.Renew)
            {
                Assert.Equal(Status.Pending, job.Status);
                if (lostReply)
                    Assert.Equal(after.RegistrationExpiresAtUtc, job.RegistrationExpiresAtUtc);
            }
            await CheckDeliveryAsync(read, job, step, lostReply);
        }
        finally
        {
            await CleanupAsync(read);
        }
    }

    private static void AssertDatabaseFailure(Exception? error)
    {
        // EF may wrap the provider exception in both execution strategy and update exceptions.
        while (error is InvalidOperationException or DbUpdateException)
            error = error.InnerException;
        Assert.IsAssignableFrom<NpgsqlException>(error);
    }

    [Fact]
    public async Task OutageAfterSmtpAcceptance_SpansMultipleBudgets_RecoversWithoutResending()
    {
        using var observer = fixture.Services.CreateScope();
        var read = observer.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var other = $"offline-{email}";
        var expired = $"expired-{email}";
        try
        {
            await PrepareAsync(Step.Authorize, email);
            var job = await Jobs(read).SingleAsync(Token);
            await PrepareAsync(Step.Renew, expired);
            var old = await read.Users.AsNoTracking().SingleAsync(u => u.Email == expired, Token);
            var oldJob = await Jobs(read, expired).SingleAsync(Token);
            using var worker = fixture.Services.CreateScope();
            var sender = Sender(worker.ServiceProvider);
            sender.OnSend = async ct =>
            {
                await fixture.PauseDatabaseAsync(ct);
                return Outcome.Accepted;
            };
            try
            {
                var processor = worker.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
                var failure = await Record.ExceptionAsync(() => processor.ProcessNextAsync(Lease, Token));
                Assert.True(failure is OperationCanceledException or NpgsqlException);
                var link = Assert.Single(sender.Messages);
                Assert.Equal(email, link.Recipient);

                // Exceed the result write deadline and several independent connection timeouts.
                foreach (var address in new[] { other, expired })
                {
                    using var request = fixture.Services.CreateScope();
                    var services = request.ServiceProvider;
                    services.GetRequiredService<ApplicationDbContext>().Database.SetConnectionString(
                        new NpgsqlConnectionStringBuilder(read.Database.GetConnectionString())
                        {
                            Pooling = false, Timeout = 2
                        }.ConnectionString);
                    var result = await services.GetRequiredService<IUserRegistrationService>().RegisterAsync(address, Token);
                    Assert.Equal(ConfirmationEmailErrors.SchedulingUnavailable, result.Error);
                    AssertDatabaseFailure(await Record.ExceptionAsync(() => services
                        .GetRequiredService<IAccountActivationService>().ActivateAsync(link.UserId, link.Code, Password, Token)));
                    AssertDatabaseFailure(await Record.ExceptionAsync(() => services
                        .GetRequiredService<ConfirmationEmailJobProcessor>().ProcessNextAsync(Lease, Token)));
                    Assert.Empty(Sender(services).Messages);
                }
            }
            finally
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                await fixture.UnpauseDatabaseAsync(recovery.Token);
            }

            Assert.False(await read.Users.AnyAsync(u => u.Email == other, Token));
            var unchanged = await read.Users.AsNoTracking().SingleAsync(u => u.Email == expired, Token);
            Assert.Equal(old.SecurityStamp, unchanged.SecurityStamp);
            Assert.Equal(old.RegistrationExpiresAtUtc, unchanged.RegistrationExpiresAtUtc);
            Assert.Equal(oldJob, await Jobs(read, expired).SingleAsync(Token));
            // Remove the unrelated pending job before advancing the original lease.
            await read.Users.Where(u => u.Email == expired).ExecuteDeleteAsync(Token);
            var pending = await read.Users.AsNoTracking().SingleAsync(u => u.Email == email, Token);
            Assert.Null(pending.PasswordHash);
            Assert.False(pending.EmailConfirmed);
            var current = await Jobs(read).SingleAsync(Token);
            Assert.Equal(job.Id, current.Id);
            await CheckDeliveryAsync(read, current, Step.Complete, lostReply: false);
            var accepted = Assert.Single(sender.Messages);
            var activated = await observer.ServiceProvider.GetRequiredService<IAccountActivationService>()
                .ActivateAsync(accepted.UserId, accepted.Code, Password, Token);
            Assert.True(activated.IsSuccess);
        }
        finally
        {
            await CleanupAsync(read);
            await read.Users.Where(u => u.Email == other || u.Email == expired).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    private async Task CheckDeliveryAsync(ApplicationDbContext read, Job job, Step step, bool lostReply)
    {
        var attempts = read.Database.SqlQuery<Attempt>($"""
            SELECT "Id", "Outcome", "CompletedAtUtc" FROM "ConfirmationEmailAttempts" WHERE "JobId" = {job.Id}
            """);
        var authorized = step is Step.Complete or Step.Activate || (step == Step.Authorize && lostReply);
        Assert.Equal(authorized ? 1 : 0, job.AttemptCount);
        Assert.Equal(job.AttemptCount, await attempts.CountAsync(Token));
        if (step is Step.Register or Step.Renew)
            return;

        var sent = step == Step.Activate || (step == Step.Complete && lostReply);
        Assert.Equal(sent ? Status.Sent : Status.Processing, job.Status);
        Assert.Equal(sent, job.CompletedAtUtc.HasValue);
        if (authorized)
        {
            var attempt = await attempts.SingleAsync(Token);
            Assert.Equal(sent ? Outcome.Accepted : null, attempt.Outcome);
            Assert.Equal(sent, attempt.CompletedAtUtc.HasValue);
            if (!sent)
                Assert.Equal(job.LockId, attempt.Id);
        }
        if (step == Step.Activate)
            return;

        if (!sent)
            await read.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs" SET "LockedUntilUtc" = now() WHERE "Id" = {job.Id}
                """, Token);
        using var recovery = fixture.Services.CreateScope();
        var services = recovery.ServiceProvider;
        Assert.Equal(!sent, await services.GetRequiredService<ConfirmationEmailJobProcessor>().ProcessNextAsync(Lease, Token));
        Assert.Equal(authorized ? 0 : 1, Sender(services).Messages.Count);
        var final = await Jobs(read).SingleAsync(j => j.Id == job.Id, Token);
        var unknown = authorized && !sent;
        Assert.Equal(unknown ? Status.Failed : Status.Sent, final.Status);
        Assert.Equal(1, final.AttemptCount);
        Assert.Equal(unknown ? Outcome.DeliveryUnknown : Outcome.Accepted, (await attempts.SingleAsync(Token)).Outcome);
    }

    private async Task<string?> PrepareAsync(Step step, string address)
    {
        using var setup = fixture.Services.CreateScope();
        var services = setup.ServiceProvider;
        var result = await services.GetRequiredService<IUserRegistrationService>().RegisterAsync(address, Token);
        Assert.True(result.IsSuccess);
        if (step == Step.Renew)
            await services.GetRequiredService<ApplicationDbContext>().Users.Where(u => u.Email == address)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.RegistrationExpiresAtUtc, DateTimeOffset.UtcNow.AddHours(-1)), Token);
        if (step != Step.Activate)
            return null;

        Assert.True(await services.GetRequiredService<ConfirmationEmailJobProcessor>().ProcessNextAsync(Lease, Token));
        var message = Assert.Single(Sender(services).Messages);
        Assert.Equal(result.Value.UserId, message.UserId);
        return message.Code;
    }

    private static RecordingEmailSender Sender(IServiceProvider services) =>
        Assert.IsType<RecordingEmailSender>(services.GetRequiredService<IConfirmationEmailSender>());

    private async Task CleanupAsync(ApplicationDbContext db)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM "ConfirmationEmailAttempts" a USING "ConfirmationEmailJobs" j, "AspNetUsers" u
            WHERE a."JobId" = j."Id" AND j."UserId" = u."Id" AND u."Email" = {email}
            """, CancellationToken.None);
        await db.Users.Where(u => u.Email == email).ExecuteDeleteAsync(CancellationToken.None);
    }

    private static async Task TerminateBeforeCommitAsync(ApplicationDbContext control, ApplicationDbContext db,
        Step step, Func<Task> operation)
    {
        // Deferred trigger runs after the writes, inside the committing transaction, even for
        // Identity's single implicit UPDATE. Only the session under test can terminate itself.
        await db.Database.OpenConnectionAsync(Token);
        var pid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
        var (table, action) = step switch
        {
            Step.Activate => ("AspNetUsers", "UPDATE"),
            Step.Authorize => ("ConfirmationEmailAttempts", "INSERT"),
            Step.Complete => ("ConfirmationEmailAttempts", "UPDATE"),
            _ => ("ConfirmationEmailJobs", "INSERT")
        };
        var install = $"""
            CREATE FUNCTION disconnect_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF pg_backend_pid() = {pid} THEN
                    PERFORM pg_terminate_backend(pg_backend_pid());
                END IF;
                RETURN NEW;
            END; $$;
            CREATE CONSTRAINT TRIGGER disconnect_commit AFTER {action} ON "{table}"
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION disconnect_commit();
            """;
        await control.Database.ExecuteSqlRawAsync(install, Token);
        try
        {
            await operation();
        }
        finally
        {
            await control.Database.ExecuteSqlRawAsync("DROP FUNCTION disconnect_commit() CASCADE", CancellationToken.None);
        }
        Assert.False(await control.Database.SqlQuery<bool>($"""
            SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE pid = {pid}) AS "Value"
            """).SingleAsync(Token));
    }
}
