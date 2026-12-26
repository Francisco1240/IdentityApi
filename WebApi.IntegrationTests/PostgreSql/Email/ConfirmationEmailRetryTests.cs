using WebApi.IntegrationTests.Observability;
using Application.Abstractions.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using static WebApi.IntegrationTests.PostgreSql.Email.EmailJobTestData;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailRetryTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    [Fact]
    public async Task Retry_ReauthorizesAfterCooldownAndStopsAtTheLimit()
    {
        using var metrics = new ActivationMeasurements();
        await Api.WithJobAsync(async (db, id, processor, sender) =>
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
            Assert.Equal(1, metrics.Sum("attempts", "outcome=authorized", "reason=none"));
            Assert.Equal(1, metrics.Sum("attempts", "outcome=failed", "reason=connection"));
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
            Assert.Equal(3, metrics.Sum("attempts", "outcome=authorized", "reason=none"));
            Assert.Equal(2, metrics.Sum("attempts", "outcome=failed", "reason=transient"));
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
        await Api.WithJobAsync(async (db, id, processor, sender) =>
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
            string[] expected = outcome switch
            {
                Outcome.AuthenticationFailed => ["outcome=failed", "reason=authentication"],
                Outcome.PermanentFailure => ["outcome=failed", "reason=permanent"],
                _ => ["outcome=unknown", "reason=smtp"]
            };
            Assert.Equal(1, metrics.Sum("attempts", expected));
            if (outcome == Outcome.DeliveryUnknown)
            {
                using var scope = Api.Services.CreateScope();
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
    public async Task RetryBeyondRegistrationExpiry_CancelsJob()
    {
        await Api.WithJobAsync(async (db, id, processor, sender) =>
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
}
