using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Persistence.Identity;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;

namespace Persistence.Email;

public sealed record EmailRestriction(DateTimeOffset Until, bool Quota);

// Producers can check the recipient's schedule but cannot reserve SMTP capacity.
public interface IRecipientAvailability
{
    Task<EmailRestriction?> RestrictionAsync(string email, CancellationToken cancellationToken);
}

internal enum AttemptAuthorization { Rejected, Deferred, Granted }

internal sealed class ConfirmationEmailAttemptLimiter(ApplicationDbContext db, RecipientKeyGenerator keys,
    IOptions<ConfirmationEmailPolicyOptions> options) : IRecipientAvailability
{
    public Task<EmailRestriction?> RestrictionAsync(string email, CancellationToken cancellationToken) =>
        RestrictionAsync(keys.Generate(email), false, cancellationToken);

    // The Nth newest start leaves the rolling window when another attempt becomes possible.
    // Include unfinished attempts, even if the originating account or job has been deleted.
    private Task<EmailRestriction?> RestrictionAsync(byte[] key, bool global, CancellationToken token)
    {
        var policy = options.Value;
        return db.Database.SqlQuery<EmailRestriction>($"""
            WITH deadlines AS MATERIALIZED (
            SELECT GREATEST(
                (SELECT max("StartedAtUtc") + {policy.RecipientCooldown}
                    FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}),
                (SELECT max(CASE WHEN j."Id" IS NULL OR j."Status" = 4 THEN
                        -- PostgreSQL LEAST ignores NULL: before recovery use the fixed deadline.
                        -- A late sweep must not restart a cooldown that already elapsed.
                        LEAST(a."CompletedAtUtc", a."StartedAtUtc" + {policy.RecoveryWindow})
                    ELSE a."CompletedAtUtc" END) + {policy.UnknownDeliveryCooldown}
                    FROM "ConfirmationEmailAttempts" a
                    LEFT JOIN "ConfirmationEmailJobs" j ON j."Id" = a."JobId"
                    WHERE a."RecipientKey" = {key}
                      AND (a."Outcome" IS NULL OR a."Outcome" = {(short)Outcome.DeliveryUnknown}))
            ) AS cooldown, GREATEST(
                (SELECT "StartedAtUtc" + interval '1 hour' FROM "ConfirmationEmailAttempts"
                    WHERE "RecipientKey" = {key} AND "StartedAtUtc" > statement_timestamp() - interval '1 hour'
                    ORDER BY "StartedAtUtc" DESC LIMIT 1 OFFSET {policy.RecipientHourlyLimit - 1}),
                (SELECT "StartedAtUtc" + interval '24 hours' FROM "ConfirmationEmailAttempts"
                    WHERE "RecipientKey" = {key} AND "StartedAtUtc" > statement_timestamp() - interval '24 hours'
                    ORDER BY "StartedAtUtc" DESC LIMIT 1 OFFSET {policy.RecipientDailyLimit - 1}),
                CASE WHEN {global} THEN GREATEST(
                    (SELECT "StartedAtUtc" + interval '1 minute' FROM "ConfirmationEmailAttempts"
                        WHERE "StartedAtUtc" > statement_timestamp() - interval '1 minute'
                        ORDER BY "StartedAtUtc" DESC LIMIT 1 OFFSET {policy.GlobalMinuteLimit - 1}),
                    (SELECT "StartedAtUtc" + interval '1 hour' FROM "ConfirmationEmailAttempts"
                        WHERE "StartedAtUtc" > statement_timestamp() - interval '1 hour'
                        ORDER BY "StartedAtUtc" DESC LIMIT 1 OFFSET {policy.GlobalHourlyLimit - 1}),
                    (SELECT "StartedAtUtc" + interval '24 hours' FROM "ConfirmationEmailAttempts"
                        WHERE "StartedAtUtc" > statement_timestamp() - interval '24 hours'
                        ORDER BY "StartedAtUtc" DESC LIMIT 1 OFFSET {policy.GlobalDailyLimit - 1})
                ) END
            ) AS quota)
            SELECT GREATEST(cooldown, quota) AS "Until",
                quota IS NOT NULL AND (cooldown IS NULL OR quota >= cooldown) AS "Quota"
            FROM deadlines WHERE GREATEST(cooldown, quota) > statement_timestamp()
            """).SingleOrDefaultAsync(token);
    }

    internal async Task<AttemptAuthorization> AuthorizeAsync(Guid jobId, Guid lockId, ApplicationUser user, CancellationToken token)
    {
        var key = keys.Generate(user.Email!);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        // Preserve the user -> job lock order used by renewal. Never wait for those rows under the global lock.
        var eligible = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "AspNetUsers"
            WHERE "Id" = {user.Id} AND "Email" = {user.Email}
              AND "SecurityStamp" IS NOT DISTINCT FROM {user.SecurityStamp}
              AND "RegistrationExpiresAtUtc" = {user.RegistrationExpiresAtUtc}
              AND NOT "EmailConfirmed" AND "PasswordHash" IS NULL
            FOR UPDATE
            """).ToListAsync(token);
        if (eligible.Count != 1)
            return AttemptAuthorization.Rejected;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT 1 FROM "ConfirmationEmailJobs" WHERE "Id" = {jobId} FOR UPDATE
            """, token);

        // One database-wide lock namespace for IdentityApi activation SMTP. READ COMMITTED
        // gives the next statement a fresh snapshot after the previous authorizer commits.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(45455, 2)", token);
        var blockedUntil = (await RestrictionAsync(key, true, token))?.Until;
        if (blockedUntil >= user.RegistrationExpiresAtUtc)
            return AttemptAuthorization.Rejected;

        if (blockedUntil is { } next)
        {
            var released = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs"
                SET "Status" = 0, "NextAttemptAtUtc" = GREATEST("NextAttemptAtUtc", {next}),
                    "LockId" = NULL, "LockedUntilUtc" = NULL
                WHERE "Id" = {jobId} AND "Status" = 1 AND "LockId" = {lockId}
                  AND "UserId" = {user.Id} AND "RegistrationExpiresAtUtc" = {user.RegistrationExpiresAtUtc}
                  AND "LockedUntilUtc" > clock_timestamp()
                  AND NOT EXISTS (SELECT 1 FROM "ConfirmationEmailAttempts" WHERE "Id" = {lockId})
                """, token);
            await transaction.CommitAsync(token);
            return released == 1 ? AttemptAuthorization.Deferred : AttemptAuthorization.Rejected;
        }

        var authorized = await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH claimed AS (
                UPDATE "ConfirmationEmailJobs" j SET "AttemptCount" = j."AttemptCount" + 1
                WHERE j."Id" = {jobId} AND j."LockId" = {lockId} AND j."Status" = 1
                  AND j."AttemptCount" < {options.Value.MaxAttemptsPerJob}
                  AND j."LockedUntilUtc" > clock_timestamp() AND j."NextAttemptAtUtc" <= clock_timestamp()
                  AND j."RegistrationExpiresAtUtc" > clock_timestamp()
                  AND j."UserId" = {user.Id} AND j."RegistrationExpiresAtUtc" = {user.RegistrationExpiresAtUtc}
                  AND NOT EXISTS (SELECT 1 FROM "ConfirmationEmailAttempts" WHERE "Id" = {lockId})
                RETURNING j."Id"
            )
            INSERT INTO "ConfirmationEmailAttempts" ("Id", "JobId", "RecipientKey", "StartedAtUtc")
            SELECT {lockId}, "Id", {key}, clock_timestamp() FROM claimed
            """, token);
        if (authorized != 1)
            return AttemptAuthorization.Rejected;

        await transaction.CommitAsync(token);
        ConfirmationEmailMetrics.Authorized();
        return AttemptAuthorization.Granted;
    }
}
