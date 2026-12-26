using WebApi.IntegrationTests.Observability;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using static WebApi.IntegrationTests.PostgreSql.Email.EmailJobTestData;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailRecoveryTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    [Fact]
    public async Task LockedRowsAreSkippedAndRecoveredOwnerFencesLateCompletion()
    {
        using var metrics = new ActivationMeasurements();
        await Api.WithJobAsync(async (db, id, processor, sender) =>
        {
            using var other = Api.Services.CreateScope();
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
            Assert.Equal(1, metrics.Sum("attempts", "outcome=unknown", "reason=recovery"));
            Assert.Equal(0, metrics.Sum("attempts", "outcome=accepted", "reason=none"));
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
    public async Task ProcessingAttempt_RemainsOwnedByLeaseRecoveryEvenAfterMaximumLease()
    {
        await Api.WithJobAsync(async (db, id, processor, sender) =>
        {
            using var other = Api.Services.CreateScope();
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
        await Api.WithJobAsync(async (db, id, processor, sender) =>
        {
            using var other = Api.Services.CreateScope();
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
                    using var competitor = Api.Services.CreateScope();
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
                ? ["outcome=unknown", "reason=recovery"] : ["outcome=accepted", "reason=none"]));
            Assert.Equal(0, metrics.Sum("retries"));
            Assert.False(await processor.ProcessNextAsync(Lease, Token));
            Assert.Single(sender.Messages);
        });
    }

    [Fact]
    public async Task ExpiredOwner_CannotCommitLateResultEvenBeforeRecovery()
    {
        using var metrics = new ActivationMeasurements();
        await Api.WithJobAsync(async (db, id, processor, sender) =>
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
}
