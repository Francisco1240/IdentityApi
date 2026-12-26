using WebApi.IntegrationTests.Observability;
using Application.Abstractions.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using Persistence.Identity;
using Serilog.Formatting.Compact;
using WebApi.BackgroundServices;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using static WebApi.IntegrationTests.PostgreSql.Email.EmailJobTestData;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailProcessorTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    [Fact]
    public async Task NotificationTransfer_PreservesUnmatchedObligationAndProcessesNextAccount()
    {
        using var scope = Api.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var mail = services.GetRequiredService<SecurityMail>();
        var deleted = await AdministrationTests.CreateActiveAsync(services, "removed@example.test");
        mail.Notify(deleted, "removed@example.test", "logout.all", EmailPurpose.SessionsRevoked);
        await db.SaveChangesAsync(Token);
        await db.Users.Where(u => u.Id == deleted).ExecuteDeleteAsync(Token);
        var active = await AdministrationTests.CreateActiveAsync(services, "active@example.test");
        mail.Notify(active, "active@example.test", "password.changed", EmailPurpose.PasswordChanged);
        await db.SaveChangesAsync(Token);
        await mail.PromoteAsync(Token);
        await mail.PromoteAsync(Token);
        var processor = services.GetRequiredService<ConfirmationEmailJobProcessor>();
        Assert.True(await processor.ProcessNextAsync(Lease, Token));
        Assert.Equal(active, Assert.Single(Sender(scope).Messages).UserId);
        var pending = await db.Set<SecurityAuditEvent>().AsNoTracking().SingleAsync(e => e.PendingNotification != null, Token);
        Assert.Equal(deleted, pending.UserId);
        Assert.NotNull(pending.ProtectedRecipient);
        using var metrics = new ActivationMeasurements();
        await processor.RecordQueueAsync(Token);
        Assert.Equal(1, metrics.Gauge("pending_notices"));
        Assert.True(metrics.Gauge("oldest_notice") >= 0);
    }

    [Fact]
    public async Task QueueGauges_CountActiveJobsButOnlyAgePendingJobs()
    {
        await Api.WithJobAsync(async (db, id, processor, _) =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs" SET "CreatedAtUtc" = now() - interval '5 minutes',
                    "NextAttemptAtUtc" = now() + interval '10 minutes' WHERE "UserId" = {id}
                """, Token);
            using (var metrics = new ActivationMeasurements())
            {
                await processor.RecordQueueAsync(Token);
                Assert.Equal(1, metrics.Gauge("active"));
                Assert.Equal(1d / 5000, metrics.Gauge("occupancy"));
                Assert.InRange(metrics.Gauge("oldest_pending"), 300, 320);
            }
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs" SET "Status" = 1, "LockId" = gen_random_uuid(),
                    "LockedUntilUtc" = now() + interval '90 seconds' WHERE "UserId" = {id}
                """, Token);
            using var processing = new ActivationMeasurements();
            await processor.RecordQueueAsync(Token);
            Assert.Equal(1, processing.Gauge("active"));
            Assert.Equal(0, processing.Gauge("oldest_pending"));
        });
    }

    [Fact]
    public async Task WorkerSurvivesRejectedClaimAndSanitizesDatabaseDiagnostics()
    {
        await Api.WithJobAsync(async (db, id, _, _) =>
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION reject_claim() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'private-claim-marker %', NEW."UserId";
                END; $$;
                CREATE TRIGGER reject_claim AFTER UPDATE ON "ConfirmationEmailJobs"
                FOR EACH ROW WHEN (NEW."Status" = 1) EXECUTE FUNCTION reject_claim();
                """, Token);
            try
            {
                using var worker = ActivatorUtilities.CreateInstance<ConfirmationEmailWorker>(Api.Services);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
                budget.CancelAfter(TimeSpan.FromSeconds(15));
                var offset = Api.Logs.Events.Length;
                await worker.StartAsync(budget.Token);
                try
                {
                    while (!Api.Logs.Events.Skip(offset).Any(e =>
                        e.MessageTemplate.Text.StartsWith("Email job processing failed", StringComparison.Ordinal)))
                        await Task.Delay(25, budget.Token);
                    Assert.False(worker.ExecuteTask!.IsCompleted);
                }
                finally
                {
                    await worker.StopAsync(Token);
                }
                Assert.Equal((short)0, await StatusAsync(db, id));
                using var output = new StringWriter();
                var formatter = new CompactJsonFormatter();
                foreach (var entry in Api.Logs.Events.Skip(offset))
                    formatter.Format(entry, output);
                var failures = Api.Traces.Activities.Where(a => a.Source.Name == "Npgsql" &&
                    Equals(a.GetTagItem("db.response.status_code"), "P0001")).ToArray();
                Assert.NotEmpty(failures);
                foreach (var span in failures)
                {
                    Assert.Null(span.GetTagItem("db.query.text"));
                    output.WriteLine($"{span.DisplayName} {span.StatusDescription} {string.Join(" ", span.TagObjects)}");
                    foreach (var evt in span.Events)
                        output.WriteLine($"{evt.Name} {string.Join(" ", evt.Tags)}");
                }
                Assert.False(output.ToString().Contains("private-claim-marker", StringComparison.Ordinal));
                Assert.False(output.ToString().Contains(id.ToString(), StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("""
                    DROP TRIGGER reject_claim ON "ConfirmationEmailJobs";
                    DROP FUNCTION reject_claim();
                    """, CancellationToken.None);
            }
        });
    }

    [Fact]
    public async Task FailedAttemptInsert_RollsBackCounterAndNeverInvokesSmtp()
    {
        using var metrics = new ActivationMeasurements();
        await Api.WithJobAsync(async (db, id, processor, sender) =>
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION reject_attempt() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'private-attempt-marker';
                END; $$;
                CREATE TRIGGER reject_attempt AFTER INSERT ON "ConfirmationEmailAttempts"
                FOR EACH ROW EXECUTE FUNCTION reject_attempt();
                """, Token);
            try
            {
                var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => processor.ProcessNextAsync(Lease, Token));
                Assert.Equal("P0001", error.SqlState);
                Assert.Equal(0, metrics.Sum("attempts"));
                Assert.Empty(sender.Messages);
                Assert.True(await db.Database.SqlQuery<bool>($"""
                    SELECT (j."AttemptCount" = 0 AND NOT EXISTS (
                        SELECT 1 FROM "ConfirmationEmailAttempts" a WHERE a."JobId" = j."Id")) AS "Value"
                    FROM "ConfirmationEmailJobs" j WHERE j."UserId" = {id}
                    """).SingleAsync(Token));
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("""
                    DROP TRIGGER reject_attempt ON "ConfirmationEmailAttempts";
                    DROP FUNCTION reject_attempt();
                    """, CancellationToken.None);
            }
        });
    }

    [Fact]
    public async Task ObsoleteGenerationIsCancelledWithoutSending()
    {
        await Api.WithJobAsync(async (db, id, processor, sender) =>
        {
            await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(update =>
                update.SetProperty(u => u.RegistrationExpiresAtUtc, DateTimeOffset.UtcNow.AddDays(30)), Token);
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.Empty(sender.Messages);
            Assert.Equal((short)4, await StatusAsync(db, id));
        });
    }

    [Fact]
    public async Task ShutdownDuringSmtpPersistsAcceptanceAndStopsFurtherClaims()
    {
        using var metrics = new ActivationMeasurements();
        await Api.WithJobAsync(async (db, id, processor, sender) =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            sender.OnSend = token =>
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(Outcome.Accepted);
            };
            Assert.True(await processor.ProcessNextAsync(Lease, stop.Token));
            Assert.Equal((short)2, await StatusAsync(db, id));
            Assert.Equal(1, metrics.Sum("attempts", "outcome=accepted", "reason=none"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessNextAsync(Lease, stop.Token));
            Assert.Single(sender.Messages);
        });
    }
}
