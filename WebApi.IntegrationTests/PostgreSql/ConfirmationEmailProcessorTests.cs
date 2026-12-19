using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using Serilog.Formatting.Compact;
using WebApi.BackgroundServices;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailProcessorTests(PostgreSqlFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task WorkerSurvivesRejectedClaimAndSanitizesDatabaseDiagnostics()
    {
        await WithJobAsync(async (db, id, _, _) =>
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
                using var worker = ActivatorUtilities.CreateInstance<ConfirmationEmailWorker>(fixture.Services);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(Token);
                budget.CancelAfter(TimeSpan.FromSeconds(15));
                var offset = fixture.Logs.Events.Length;
                await worker.StartAsync(budget.Token);
                try
                {
                    while (!fixture.Logs.Events.Skip(offset).Any(e =>
                        e.MessageTemplate.Text.StartsWith("Activation job processing failed", StringComparison.Ordinal)))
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
                foreach (var entry in fixture.Logs.Events.Skip(offset))
                    formatter.Format(entry, output);
                var failures = fixture.Traces.Activities.Where(a => a.Source.Name == "Npgsql" &&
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
    public async Task LockedRowsAreSkippedAndRecoveredOwnerFencesLateCompletion()
    {
        await WithJobAsync(async (db, id, processor, sender) =>
        {
            using var other = fixture.Services.CreateScope();
            var second = other.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
            var store = other.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await using (var transaction = await store.Database.BeginTransactionAsync(Token))
            {
                await store.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT 1 FROM "ConfirmationEmailJobs" WHERE "UserId" = {id} FOR UPDATE
                    """, Token);
                Assert.False(await processor.ProcessNextAsync(Lease, Token));
                await transaction.RollbackAsync(Token);
            }

            var successor = Sender(other);
            successor.OnSend = _ => Task.FromResult(Outcome.DeliveryUnknown);
            var checkedOwnership = false;
            sender.OnSend = async token =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                Assert.False(await second.ProcessNextAsync(Lease, token));
                // The lease is committed and another session can update it during SMTP.
                Assert.Equal(1, await store.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "ConfirmationEmailJobs" SET "LockedUntilUtc" = now() - interval '1 second'
                    WHERE "UserId" = {id} AND "Status" = 1
                    """, token));
                Assert.True(await second.ProcessNextAsync(Lease, token));
                checkedOwnership = true;
                return Outcome.Accepted;
            };
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.True(checkedOwnership);
            Assert.Single(sender.Messages);
            Assert.Single(successor.Messages);
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT ("Status" = 3 AND "FailureCode" = 'DeliveryUnknown' AND "LockId" IS NULL
                    AND "LockedUntilUtc" IS NULL AND "CompletedAtUtc" IS NOT NULL) AS "Value"
                FROM "ConfirmationEmailJobs" WHERE "UserId" = {id}
                """).SingleAsync(Token));
            Assert.False(await second.ProcessNextAsync(Lease, Token));
        });
    }

    [Fact]
    public async Task ObsoleteGenerationIsCancelledWithoutSending()
    {
        await WithJobAsync(async (db, id, processor, sender) =>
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
        await WithJobAsync(async (db, id, processor, sender) =>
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
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.ProcessNextAsync(Lease, stop.Token));
            Assert.Single(sender.Messages);
        });
    }

    private static Task<short> StatusAsync(ApplicationDbContext db, Guid id) =>
        db.Database.SqlQuery<short>($"""
            SELECT "Status" AS "Value" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id}
            """).SingleAsync(Token);

    private static RecordingEmailSender Sender(IServiceScope scope) =>
        Assert.IsType<RecordingEmailSender>(scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>());

    private async Task WithJobAsync(Func<ApplicationDbContext, Guid, ConfirmationEmailJobProcessor,
        RecordingEmailSender, Task> test)
    {
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var registration = services.GetRequiredService<IUserRegistrationService>();
        var result = await registration.RegisterAsync($"worker-{Guid.NewGuid():N}@example.test", Token);
        var id = result.Value.UserId;
        try
        {
            await test(db, id, services.GetRequiredService<ConfirmationEmailJobProcessor>(), Sender(scope));
        }
        finally
        {
            await db.Users.Where(u => u.Id == id).ExecuteDeleteAsync(CancellationToken.None);
        }
    }
}
