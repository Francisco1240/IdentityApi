using Application.Abstractions.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Persistence;
using Persistence.Email;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailCleanupTests(PostgreSqlFixture fixture)
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task ExpiryDuringResend_CleanupWaitsAndSeesCommittedJob()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var observer = fixture.Services.CreateScope();
        var db = observer.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var email = $"expiry-{Guid.NewGuid():N}@example.test";
        var expiry = DateTimeOffset.UtcNow.AddMinutes(1);
        var user = new ApplicationUser { UserName = email, Email = email, RegistrationExpiresAtUtc = expiry };
        var users = observer.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True((await users.CreateAsync(user)).Succeeded);
        try
        {
            using var producer = fixture.Services.CreateScope();
            using var cleaner = fixture.Services.CreateScope();
            var scheduler = producer.ServiceProvider.GetRequiredService<IConfirmationEmailScheduler>();
            var cleanup = new PendingRegistrationCleanup(cleaner.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
                new FixedClock(expiry.AddSeconds(1)), cleaner.ServiceProvider.GetRequiredService<IOptions<RegistrationOptions>>());

            // Allow capacity reads but pause the actual INSERT while the producer owns the user lock.
            await using var gate = await db.Database.BeginTransactionAsync(token);
            await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "ConfirmationEmailJobs" IN SHARE MODE""", token);
            var resend = scheduler.ScheduleResendAsync(email, token);
            while (!await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT FROM pg_locks WHERE NOT granted AND mode = 'RowExclusiveLock'
                    AND relation = '"ConfirmationEmailJobs"'::regclass) AS "Value"
                """).SingleAsync(token))
                await Task.Delay(10, token);

            var deletion = cleanup.DeleteBatchAsync(token);
            while (!await db.Database.SqlQueryRaw<bool>("""
                SELECT EXISTS (SELECT FROM pg_locks WHERE NOT granted AND locktype = 'advisory'
                    AND classid = 45455 AND objid = 4) AS "Value"
                """).SingleAsync(token))
                await Task.Delay(10, token);
            await gate.CommitAsync(token);
            Assert.True((await resend).IsSuccess);
            Assert.Equal(0, await deletion);
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT FROM "ConfirmationEmailJobs" WHERE "UserId" = {user.Id} AND "Status" = 0) AS "Value"
                """).SingleAsync(token));
        }
        finally
        {
            await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    private static async Task PinStatementClockAsync(ApplicationDbContext db, CancellationToken token)
    {
        // Pin the statement clock for this transaction only. The schema rolls back with the seeds.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SCHEMA cleanup_clock;
            CREATE FUNCTION cleanup_clock.statement_timestamp() RETURNS timestamptz
                LANGUAGE sql STABLE AS 'SELECT pg_catalog.transaction_timestamp()';
            SET LOCAL search_path TO cleanup_clock, public, pg_catalog;
            """, token);
        Assert.True(await db.Database.SqlQueryRaw<bool>("""SELECT statement_timestamp() = now() AS "Value" """).SingleAsync(token));
    }

    [Theory]
    [InlineData(10, -1, false)]
    [InlineData(10, 0, true)]
    [InlineData(70, 0, true)]
    [InlineData(75, -1, true)]
    [InlineData(75, 0, true)]
    public async Task DetachedCooldown_UsesFixedDeadlinesBeforeAndAfterRecovery(
        int minutes, int extraMicroseconds, bool eligible)
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await PinStatementClockAsync(db, token);
        var email = $"detached-{Guid.NewGuid():N}@example.test";
        var key = services.GetRequiredService<RecipientKeyGenerator>().Generate(email);
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT now() AS "Value" """).SingleAsync(token);
        var start = now.AddMinutes(-minutes).AddMicroseconds(-extraMicroseconds);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ConfirmationEmailAttempts" ("Id","JobId","RecipientKey","StartedAtUtc")
            VALUES (gen_random_uuid(), gen_random_uuid(), {key}, {start})
            """, token);
        var availability = services.GetRequiredService<IRecipientAvailability>();
        var cleanup = services.GetRequiredService<ConfirmationEmailCleanup>();
        var deadline = start.AddMinutes(75);
        DateTimeOffset? before = deadline > now ? deadline : null;
        Assert.Equal(before, (await availability.RestrictionAsync(email, token))?.Until);
        Assert.Equal(eligible ? 1 : 0, await cleanup.ResolveAbandonedAttemptsAsync(token));
        Assert.Equal(0, await cleanup.ResolveAbandonedAttemptsAsync(token));
        var after = eligible && deadline > now.AddMinutes(5) ? now.AddMinutes(5) : before;
        Assert.Equal(after, (await availability.RestrictionAsync(email, token))?.Until);
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT ("StartedAtUtc" = {start} AND CASE WHEN {eligible}
                THEN "Outcome" = 0 AND "CompletedAtUtc" = now()
                ELSE "Outcome" IS NULL AND "CompletedAtUtc" IS NULL END) AS "Value"
            FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}
            """).SingleAsync(token));
    }

    [Fact]
    public async Task Retention_DeletesOnlyBeyondTheConfiguredDeadlineAtMicrosecondPrecision()
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var user = new ApplicationUser();
        db.Users.Add(user);
        await db.SaveChangesAsync(token);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        await PinStatementClockAsync(db, token);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ConfirmationEmailJobs" ("Id","UserId","CreatedAtUtc","NextAttemptAtUtc",
                "RegistrationExpiresAtUtc","Status","CompletedAtUtc")
            SELECT gen_random_uuid(), {user.Id}, now()-interval '20 days', now()-interval '20 days',
                now()-interval '13 days', s, now()-days*interval '24 hours'+delta*interval '1 microsecond'
            FROM (VALUES (2,3),(4,3),(3,6)) AS jobs(s,days) CROSS JOIN generate_series(-1,1) AS delta;
            INSERT INTO "ConfirmationEmailAttempts" ("Id","JobId","RecipientKey","StartedAtUtc","CompletedAtUtc","Outcome")
            SELECT gen_random_uuid(),gen_random_uuid(),{key},now()-interval '80 hours',
                now()-interval '36 hours'+delta*interval '1 microsecond',0 FROM generate_series(-1,1) AS delta;
            """, token);
        var cleanup = new ConfirmationEmailCleanup(db, Options.Create(new ConfirmationEmailPolicyOptions
        {
            CompletedJobRetentionDays = 3, FailedJobRetentionDays = 6, AttemptRetentionHours = 36
        }));
        Assert.Equal((3, 1), await cleanup.DeleteBatchAsync(token));
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT (count(*) = 6 AND bool_and("CompletedAtUtc" >= now() -
                CASE WHEN "Status" = 3 THEN interval '144 hours' ELSE interval '72 hours' END)) AS "Value"
            FROM "ConfirmationEmailJobs" WHERE "UserId" = {user.Id}
            """).SingleAsync(token));
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT (count(*) = 2 AND min("CompletedAtUtc") = now()-interval '36 hours') AS "Value"
            FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}
            """).SingleAsync(token));
    }

    [Fact]
    public async Task CleanupMeasurements_CountOnlyDeletedRowsOnce()
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = new ApplicationUser();
        db.Users.Add(user);
        await db.SaveChangesAsync(token);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "ConfirmationEmailJobs" ("Id","UserId","CreatedAtUtc","NextAttemptAtUtc",
                    "RegistrationExpiresAtUtc","Status","CompletedAtUtc")
                VALUES (gen_random_uuid(), {user.Id}, now()-interval '20 days', now()-interval '20 days',
                    now()-interval '13 days', 2, now()-interval '17 days');
                INSERT INTO "ConfirmationEmailAttempts" ("Id","JobId","RecipientKey","StartedAtUtc","CompletedAtUtc","Outcome")
                SELECT gen_random_uuid(),gen_random_uuid(),{key},now()-interval '60 hours',
                    now()-interval '59 hours',1 FROM generate_series(1,2)
                """, token);
            using var metrics = new ActivationMeasurements();
            var cleanup = scope.ServiceProvider.GetRequiredService<ConfirmationEmailCleanup>();
            Assert.Equal((1, 2), await cleanup.DeleteBatchAsync(token));
            Assert.Equal((0, 0), await cleanup.DeleteBatchAsync(token));
            Assert.Equal(1, metrics.Sum("cleanup.deleted", "table=jobs"));
            Assert.Equal(2, metrics.Sum("cleanup.deleted", "table=attempts"));
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}
                """, CancellationToken.None);
            await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PeriodicCleanup_SkipsLockedRowsAndRevisitsThemAfterRelease()
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = new ApplicationUser();
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        db.Users.Add(user);
        await db.SaveChangesAsync(token);
        try
        {
            var locked = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "ConfirmationEmailJobs" ("Id","UserId","CreatedAtUtc","NextAttemptAtUtc",
                    "RegistrationExpiresAtUtc","Status","CompletedAtUtc")
                SELECT id, {user.Id}, now()-interval '20 days', now()-interval '20 days',
                    now()-interval '13 days', 2, now()-age_days*interval '1 day'
                FROM (VALUES ({locked}, 18), (gen_random_uuid(), 17)) AS jobs(id,age_days);
                INSERT INTO "ConfirmationEmailAttempts" ("Id","JobId","RecipientKey","StartedAtUtc")
                SELECT gen_random_uuid(),gen_random_uuid(),{key},now()-interval '60 hours'
                FROM generate_series(1,3)
                """, token);
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            // A real completion is being written in parallel. Recovery must skip the
            // attempt until commit and must then preserve the accepted result.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT 1 FROM "ConfirmationEmailJobs" WHERE "Id" = {locked} FOR UPDATE;
                UPDATE "ConfirmationEmailAttempts" SET "CompletedAtUtc" = now(), "Outcome" = 1
                WHERE "Id" = (SELECT "Id" FROM "ConfirmationEmailAttempts"
                    WHERE "RecipientKey" = {key} ORDER BY "Id" LIMIT 1)
                """, token);
            await using var factory = new PostgreSqlApiFactory(db.Database.GetConnectionString()!);
            await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConfirmationEmailPolicy:CleanupInterval"] = "00:00:00.200",
                    ["ConfirmationEmailPolicy:CleanupBatchSize"] = "1"
                })));
            using var client = host.CreateClient();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            async Task WaitForCountAsync(int expected)
            {
                while (await db.Database.SqlQuery<int>($"""
                    SELECT count(*)::int AS "Value" FROM "ConfirmationEmailJobs" WHERE "UserId" = {user.Id}
                    """).SingleAsync(deadline.Token) != expected)
                    await Task.Delay(50, deadline.Token);
            }
            await WaitForCountAsync(1);
            while (await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM "ConfirmationEmailAttempts"
                WHERE "RecipientKey" = {key} AND "Outcome" = 0 AND "CompletedAtUtc" IS NOT NULL
                """).SingleAsync(deadline.Token) != 2)
                await Task.Delay(50, deadline.Token);
            await transaction.CommitAsync(token);
            await WaitForCountAsync(0);
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT (count(*) = 3 AND count(*) FILTER (WHERE "Outcome" = 1) = 1) AS "Value"
                FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}
                """).SingleAsync(token));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailAttempts" SET "CompletedAtUtc" = now() - interval '49 hours'
                WHERE "RecipientKey" = {key}
                """, token);
            while (await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS(SELECT FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}) AS "Value"
                """).SingleAsync(deadline.Token))
                await Task.Delay(50, deadline.Token);
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}
                """, CancellationToken.None);
            await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Batches_RespectTerminalRetentionActiveJobsAndUnresolvedOrRecentlyCompletedAttempts()
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var pending = new ApplicationUser { RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(-1) };
        var processing = new ApplicationUser { RegistrationExpiresAtUtc = pending.RegistrationExpiresAtUtc };
        db.Users.AddRange(pending, processing);
        await db.SaveChangesAsync(token);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ConfirmationEmailJobs" ("Id","UserId","CreatedAtUtc","NextAttemptAtUtc",
                "RegistrationExpiresAtUtc","Status","CompletedAtUtc","LockId","LockedUntilUtc")
            SELECT gen_random_uuid(), CASE WHEN s=1 THEN {processing.Id} ELSE {pending.Id} END,
                now()-interval '40 days', now()-interval '40 days', now()-interval '1 day', s,
                now()-age_days*interval '1 day', CASE WHEN s=1 THEN gen_random_uuid() END,
                CASE WHEN s=1 THEN now()-interval '1 day' END
            FROM (VALUES (0,NULL),(1,NULL),(2,8),(4,9),(3,15),(2,6),(4,6),(3,10)) AS rows(s,age_days);

            INSERT INTO "ConfirmationEmailAttempts" ("Id","JobId","RecipientKey","StartedAtUtc","CompletedAtUtc","Outcome")
            SELECT gen_random_uuid(), gen_random_uuid(), {key}, now()-started*interval '1 hour',
                now()-finished*interval '1 hour', outcome
            FROM (VALUES (80,79,1),(72,70,3),(60,NULL,NULL),(55,0,0),(23,22,1)) AS rows(started,finished,outcome);
            """, token);

        var cleanup = new ConfirmationEmailCleanup(db, Options.Create(new ConfirmationEmailPolicyOptions { CleanupBatchSize = 1 }));
        Assert.Equal((1, 1), await cleanup.DeleteBatchAsync(token));
        Assert.Equal((1, 1), await cleanup.DeleteBatchAsync(token));
        Assert.Equal((1, 0), await cleanup.DeleteBatchAsync(token));
        Assert.Equal((0, 0), await cleanup.DeleteBatchAsync(token));
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<PendingRegistrationCleanup>().DeleteBatchAsync(token));
        Assert.Equal(new short[] { 0, 1, 2, 3, 4 }, await db.Database.SqlQuery<short>($"""
            SELECT "Status" AS "Value" FROM "ConfirmationEmailJobs"
            WHERE "UserId" IN ({pending.Id}, {processing.Id}) ORDER BY "Status"
            """).ToArrayAsync(token));
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT (count(*) = 3 AND count(*) FILTER (WHERE "Outcome" IS NULL) = 1
                AND count(*) FILTER (WHERE "Outcome" = 0) = 1
                AND count(*) FILTER (WHERE "StartedAtUtc" > now()-interval '24 hours') = 1) AS "Value"
            FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}
            """).SingleAsync(token));
    }
}
