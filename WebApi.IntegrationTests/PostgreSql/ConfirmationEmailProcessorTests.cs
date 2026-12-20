using System.Data.Common;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    public async Task QueueGauges_CountActiveJobsButOnlyAgePendingJobs()
    {
        await WithJobAsync(async (db, id, processor, _) =>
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
        using var metrics = new ActivationMeasurements();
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
            var checkedOwnership = false;
            sender.OnSend = async token =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                Assert.True(await store.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM "ConfirmationEmailJobs" j
                        JOIN "ConfirmationEmailAttempts" a ON a."Id" = j."LockId" AND a."JobId" = j."Id"
                        WHERE j."UserId" = {id} AND j."AttemptCount" = 1 AND a."Outcome" IS NULL) AS "Value"
                    """).SingleAsync(token));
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
            Assert.Equal(1, metrics.Sum("attempts", "outcome=unknown,reason=recovery"));
            Assert.Equal(0, metrics.Sum("attempts", "outcome=accepted,reason=none"));
            Assert.Single(sender.Messages);
            Assert.Empty(successor.Messages);
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT (j."Status" = 3 AND j."AttemptCount" = 1 AND j."LockId" IS NULL
                    AND j."LockedUntilUtc" IS NULL AND j."FailureCode" = 'DeliveryUnknown'
                    AND a."Outcome" = 0 AND a."CompletedAtUtc" IS NOT NULL) AS "Value"
                FROM "ConfirmationEmailJobs" j JOIN "ConfirmationEmailAttempts" a ON a."JobId" = j."Id"
                WHERE j."UserId" = {id}
                """).SingleAsync(Token));
            Assert.False(await second.ProcessNextAsync(Lease, Token));
        });
    }

    [Fact]
    public async Task Retry_ReauthorizesAfterCooldownAndStopsAtTheLimit()
    {
        using var metrics = new ActivationMeasurements();
        await WithJobAsync(async (db, id, processor, sender) =>
        {
            sender.OnSend = _ => Task.FromResult(Outcome.ConnectionFailed);
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.False(await processor.ProcessNextAsync(Lease, Token));
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT (j."Status" = 0 AND j."LockId" IS NULL AND j."CompletedAtUtc" IS NULL
                    AND j."NextAttemptAtUtc" >= a."CompletedAtUtc" + interval '60 seconds'
                    AND j."AttemptCount" = 1 AND a."Outcome" = 3) AS "Value"
                FROM "ConfirmationEmailJobs" j JOIN "ConfirmationEmailAttempts" a ON a."JobId" = j."Id"
                WHERE j."UserId" = {id}
                """).SingleAsync(Token));

            // A due retry still has to pass the recipient cooldown.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs" SET "NextAttemptAtUtc" = "CreatedAtUtc" WHERE "UserId" = {id}
                """, Token);
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.False(await processor.ProcessNextAsync(Lease, Token));
            Assert.Single(sender.Messages);
            Assert.Equal(1, metrics.Sum("attempts", "outcome=authorized,reason=none"));
            Assert.Equal(1, metrics.Sum("attempts", "outcome=failed,reason=connection"));
            Assert.Equal(1, metrics.Sum("retries", "outcome=scheduled"));

            sender.OnSend = _ => Task.FromResult(Outcome.TransientFailure);
            for (var i = 2; i <= 3; i++)
            {
                // Simulate a crash before authorization on a job with earlier attempts.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "ConfirmationEmailAttempts" SET "StartedAtUtc" = "StartedAtUtc" - interval '5 minutes',
                        "CompletedAtUtc" = "CompletedAtUtc" - interval '5 minutes'
                    WHERE "JobId" IN (SELECT "Id" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id});
                    UPDATE "ConfirmationEmailJobs" SET "NextAttemptAtUtc" = "CreatedAtUtc", "Status" = 1,
                        "LockId" = gen_random_uuid(), "LockedUntilUtc" = now()
                    WHERE "UserId" = {id} AND "Status" = 0
                    """, Token);
                Assert.True(await processor.ProcessNextAsync(Lease, Token));
                Assert.Equal(i, sender.Messages.Count);
            }
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT ("Status" = 3 AND "FailureCode" = 'TransientFailure' AND "AttemptCount" = 3
                    AND (SELECT count(*) FROM "ConfirmationEmailAttempts" a
                         WHERE a."JobId" = j."Id" AND a."CompletedAtUtc" IS NOT NULL) = 3) AS "Value"
                FROM "ConfirmationEmailJobs" j WHERE "UserId" = {id}
                """).SingleAsync(Token));
            Assert.False(await processor.ProcessNextAsync(Lease, Token));
            Assert.Equal(3, metrics.Sum("attempts", "outcome=authorized,reason=none"));
            Assert.Equal(2, metrics.Sum("attempts", "outcome=failed,reason=transient"));
            Assert.Equal(2, metrics.Sum("retries", "outcome=scheduled"));
            Assert.Equal(1, metrics.Sum("retries", "outcome=exhausted"));
        });
    }

    [Theory]
    [InlineData(Outcome.AuthenticationFailed)]
    [InlineData(Outcome.PermanentFailure)]
    [InlineData(Outcome.DeliveryUnknown)]
    public async Task TerminalFailure_NeverRetries(Outcome outcome)
    {
        using var metrics = new ActivationMeasurements();
        await WithJobAsync(async (db, id, processor, sender) =>
        {
            sender.OnSend = _ => Task.FromResult(outcome);
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT (j."Status" = 3 AND j."FailureCode" = {outcome.ToString()} AND a."Outcome" = {(short)outcome}
                    AND j."AttemptCount" = 1 AND a."CompletedAtUtc" IS NOT NULL) AS "Value"
                FROM "ConfirmationEmailJobs" j JOIN "ConfirmationEmailAttempts" a ON a."JobId" = j."Id"
                WHERE j."UserId" = {id}
                """).SingleAsync(Token));
            Assert.Equal(0, metrics.Sum("retries"));
            var expected = outcome switch
            {
                Outcome.AuthenticationFailed => "outcome=failed,reason=authentication",
                Outcome.PermanentFailure => "outcome=failed,reason=permanent",
                _ => "outcome=unknown,reason=smtp"
            };
            Assert.Equal(1, metrics.Sum("attempts", expected));
            if (outcome == Outcome.DeliveryUnknown)
            {
                using var scope = fixture.Services.CreateScope();
                var scheduler = scope.ServiceProvider.GetRequiredService<IConfirmationEmailScheduler>();
                var email = Assert.Single(sender.Messages).Recipient;
                foreach (var minutes in new[] { 2, 4 })
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE "ConfirmationEmailAttempts" SET "StartedAtUtc" = "StartedAtUtc" - {TimeSpan.FromMinutes(minutes)},
                            "CompletedAtUtc" = "CompletedAtUtc" - {TimeSpan.FromMinutes(minutes)}
                        WHERE "JobId" IN (SELECT "Id" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id})
                        """, Token);
                    Assert.True((await scheduler.ScheduleResendAsync(email, Token)).IsSuccess);
                    Assert.Equal(minutes == 2 ? 1 : 2, await db.Database.SqlQuery<int>($"""
                        SELECT count(*)::int AS "Value" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id}
                        """).SingleAsync(Token));
                }
            }
        });
    }

    [Fact]
    public async Task ProcessingAttempt_RemainsOwnedByLeaseRecoveryEvenAfterMaximumLease()
    {
        await WithJobAsync(async (db, id, processor, sender) =>
        {
            using var other = fixture.Services.CreateScope();
            var cleanup = other.ServiceProvider.GetRequiredService<ConfirmationEmailCleanup>();
            var checkedBothStates = false;
            sender.OnSend = async token =>
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "ConfirmationEmailAttempts" SET "StartedAtUtc" = now() - interval '11 minutes'
                    WHERE "JobId" IN (SELECT "Id" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id})
                    """, token);
                Assert.Equal(0, await cleanup.ResolveAbandonedAttemptsAsync(token));
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "ConfirmationEmailJobs" SET "LockedUntilUtc" = now() WHERE "UserId" = {id}
                    """, token);
                Assert.Equal(0, await cleanup.ResolveAbandonedAttemptsAsync(token));
                checkedBothStates = true;
                return Outcome.Accepted;
            };
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.True(checkedBothStates);
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.Equal((short)3, await StatusAsync(db, id));
            Assert.Single(sender.Messages);
        });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task DetachedAttempt_OnlyFirstCommittedOutcomeWins(bool renew, bool recoveryFirst)
    {
        using var metrics = new ActivationMeasurements();
        await WithJobAsync(async (db, id, processor, sender) =>
        {
            using var other = fixture.Services.CreateScope();
            var services = other.ServiceProvider;
            var store = services.GetRequiredService<ApplicationDbContext>();
            var cleanup = services.GetRequiredService<ConfirmationEmailCleanup>();
            var job = await db.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value" FROM "ConfirmationEmailJobs" WHERE "UserId" = {id}
                """).SingleAsync(Token);
            var detached = false;
            sender.OnSend = async token =>
            {
                var email = Assert.Single(sender.Messages).Recipient;
                if (renew)
                {
                    await store.Users.Where(u => u.Id == id).ExecuteUpdateAsync(update =>
                        update.SetProperty(u => u.RegistrationExpiresAtUtc, DateTimeOffset.UtcNow.AddDays(-1)), token);
                    var registration = services.GetRequiredService<IUserRegistrationService>();
                    Assert.Equal(id, (await registration.RegisterAsync(email, token)).Value.UserId);
                }
                else
                    Assert.Equal(1, await store.Users.Where(u => u.Id == id).ExecuteDeleteAsync(token));

                Assert.Equal(0, await cleanup.ResolveAbandonedAttemptsAsync(token));
                Assert.NotNull(await services.GetRequiredService<IRecipientAvailability>().RestrictionAsync(email, token));
                if (recoveryFirst)
                {
                    await store.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE "ConfirmationEmailAttempts" SET "StartedAtUtc" = now() - interval '12 minutes'
                        WHERE "JobId" = {job}
                        """, token);
                    using var competitor = fixture.Services.CreateScope();
                    var second = competitor.ServiceProvider.GetRequiredService<ConfirmationEmailCleanup>();
                    var counts = await Task.WhenAll(cleanup.ResolveAbandonedAttemptsAsync(token),
                        second.ResolveAbandonedAttemptsAsync(token));
                    Assert.Equal(1, counts.Sum());
                }
                detached = true;
                return Outcome.Accepted;
            };
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.True(detached);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailAttempts" SET "StartedAtUtc" = now() - interval '15 minutes'
                WHERE "JobId" = {job}
                """, Token);
            Assert.Equal(0, await cleanup.ResolveAbandonedAttemptsAsync(Token));
            Assert.Equal((short)(recoveryFirst ? Outcome.DeliveryUnknown : Outcome.Accepted),
                await db.Database.SqlQuery<short>($"""
                    SELECT "Outcome" AS "Value" FROM "ConfirmationEmailAttempts" WHERE "JobId" = {job}
                    """).SingleAsync(Token));
            Assert.Equal(2, metrics.Sum("attempts")); // One authorization and one terminal outcome.
            Assert.Equal(1, metrics.Sum("attempts", recoveryFirst
                ? "outcome=unknown,reason=recovery" : "outcome=accepted,reason=none"));
            Assert.Equal(0, metrics.Sum("retries"));
            Assert.False(await processor.ProcessNextAsync(Lease, Token));
            Assert.Single(sender.Messages);
        });
    }

    [Fact]
    public async Task ExpiredOwner_CannotCommitLateResultEvenBeforeRecovery()
    {
        using var metrics = new ActivationMeasurements();
        await WithJobAsync(async (db, id, processor, sender) =>
        {
            sender.OnSend = async token =>
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE "ConfirmationEmailJobs" SET "LockedUntilUtc" = now() WHERE "UserId" = {id}
                    """, token);
                return Outcome.TransientFailure;
            };
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.Equal(1, metrics.Sum("attempts"));
            Assert.Equal(0, metrics.Sum("retries"));
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT (j."Status" = 1 AND a."Outcome" IS NULL AND a."CompletedAtUtc" IS NULL) AS "Value"
                FROM "ConfirmationEmailJobs" j JOIN "ConfirmationEmailAttempts" a ON a."Id" = j."LockId"
                WHERE j."UserId" = {id}
                """).SingleAsync(Token));
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.Equal((short)3, await StatusAsync(db, id));
            Assert.Single(sender.Messages);
        });
    }

    [Fact]
    public async Task RetryBeyondRegistrationExpiry_CancelsJob()
    {
        await WithJobAsync(async (db, id, processor, sender) =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "AspNetUsers" SET "RegistrationExpiresAtUtc" = now() + interval '30 seconds' WHERE "Id" = {id};
                UPDATE "ConfirmationEmailJobs" SET "RegistrationExpiresAtUtc" =
                    (SELECT "RegistrationExpiresAtUtc" FROM "AspNetUsers" WHERE "Id" = {id}) WHERE "UserId" = {id}
                """, Token);
            sender.OnSend = _ => Task.FromResult(Outcome.TransientFailure);
            Assert.True(await processor.ProcessNextAsync(Lease, Token));
            Assert.Single(sender.Messages);
            Assert.Equal((short)4, await StatusAsync(db, id));
        });
    }

    public enum PreparationCase { Recover, Exhaust, Stop, Deadline, ExpiredLease, Permanent }

    [Theory]
    [InlineData(PreparationCase.Recover, 2, 2)]
    [InlineData(PreparationCase.Exhaust, 2, 3)]
    [InlineData(PreparationCase.Stop, 1, 0)]
    [InlineData(PreparationCase.Deadline, 1, 3)]
    [InlineData(PreparationCase.ExpiredLease, 2, 1)]
    [InlineData(PreparationCase.Permanent, 1, 3)]
    public async Task PreparationFailure_OnlyRetriesRecoverableReadsWithinOriginalBudget(
        PreparationCase scenario, int reads, short status)
    {
        await WithJobAsync(async (store, id, _, _) =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var clock = new DeliveryClock();
            await using var blocker = await store.Database.BeginTransactionAsync(Token);
            // The claim only touches jobs. PostgreSQL will reject the eligibility read with 55P03.
            await store.Database.ExecuteSqlRawAsync("LOCK TABLE \"AspNetUsers\" IN ACCESS EXCLUSIVE MODE", Token);
            var probe = new PreparationProbe(scenario, async () =>
            {
                if (scenario == PreparationCase.Stop)
                    stop.Cancel();
                if (scenario == PreparationCase.Deadline)
                    clock.Expire();
                if (scenario == PreparationCase.ExpiredLease)
                    await store.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE "ConfirmationEmailJobs" SET "LockedUntilUtc" = now() WHERE "UserId" = {id}
                        """, Token);
                if (scenario != PreparationCase.Exhaust)
                    await blocker.CommitAsync(Token);
            });
            await using var factory = new PostgreSqlApiFactory(store.Database.GetConnectionString()!);
            await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.ConfigureDbContext<ApplicationDbContext>(options => options.AddInterceptors(probe));
            }));
            using var worker = host.Services.CreateScope();
            var db = worker.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.OpenConnectionAsync(Token);
            await db.Database.ExecuteSqlRawAsync("SET lock_timeout = '250ms'", Token);
            var processor = worker.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
            Assert.True(await processor.ProcessNextAsync(Lease, stop.Token));
            if (scenario == PreparationCase.Exhaust)
                await blocker.RollbackAsync(Token);

            Assert.Equal(reads, probe.Reads);
            Assert.Equal(1, clock.Budgets);
            Assert.Equal(scenario == PreparationCase.Permanent ? "22012" : "55P03", probe.FirstError);
            var sends = scenario == PreparationCase.Recover ? 1 : 0;
            Assert.Equal(sends, Sender(worker).Messages.Count);
            Assert.Empty(db.ChangeTracker.Entries());
            Assert.True(await store.Database.SqlQuery<bool>($"""
                SELECT ("Status" = {status} AND "AttemptCount" = {sends}
                    AND ("CompletedAtUtc" IS NOT NULL) = ({status} IN (2, 3))
                    AND ("LockId" IS NOT NULL) = ({status} = 1)
                    AND ({status} <> 3 OR "FailureCode" = 'TransientFailure')
                    AND (SELECT count(*) FROM "ConfirmationEmailAttempts" a WHERE a."JobId" = j."Id") = {sends})
                    AS "Value" FROM "ConfirmationEmailJobs" j WHERE "UserId" = {id}
                """).SingleAsync(Token));

            if (scenario == PreparationCase.Exhaust)
            {
                var email = await store.Users.Where(u => u.Id == id).Select(u => u.Email!).SingleAsync(Token);
                var scheduler = worker.ServiceProvider.GetRequiredService<IConfirmationEmailScheduler>();
                Assert.True((await scheduler.ScheduleResendAsync(email, Token)).IsSuccess);
                Assert.True(await processor.ProcessNextAsync(Lease, Token));
                Assert.Equal(id, Assert.Single(Sender(worker).Messages).UserId);
            }
        });
    }

    private sealed class PreparationProbe(PreparationCase scenario, Func<Task> afterFailure) : DbCommandInterceptor
    {
        public int Reads { get; private set; }
        public string? FirstError { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("JOIN \"AspNetUsers\"", StringComparison.Ordinal))
            {
                Reads++;
                if (scenario == PreparationCase.Permanent)
                    command.CommandText = "SELECT 1 / 0";
            }
            return ValueTask.FromResult(result);
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Reads != 1 || eventData.Exception is not Npgsql.PostgresException error)
                return Task.CompletedTask;
            FirstError = error.SqlState;
            return afterFailure();
        }
    }

    private sealed class DeliveryClock : TimeProvider
    {
        private Action? expire;
        public int Budgets { get; private set; }
        public void Expire() => expire!();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(30))
            {
                Budgets++;
                expire = () => callback(state);
            }
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public async Task FailedAttemptInsert_RollsBackCounterAndNeverInvokesSmtp()
    {
        using var metrics = new ActivationMeasurements();
        await WithJobAsync(async (db, id, processor, sender) =>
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
        using var metrics = new ActivationMeasurements();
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
            Assert.Equal(1, metrics.Sum("attempts", "outcome=accepted,reason=none"));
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
