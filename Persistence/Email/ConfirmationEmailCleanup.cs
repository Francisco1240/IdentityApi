using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;

namespace Persistence.Email;

public sealed class ConfirmationEmailCleanup(ApplicationDbContext db, IOptions<ConfirmationEmailPolicyOptions> options)
{
    public async Task<int> ResolveAbandonedAttemptsAsync(CancellationToken cancellationToken)
    {
        // A cancelled job never becomes active again. Processing jobs, including expired
        // leases, remain exclusively owned by the normal reservation recovery path.
        var resolved = await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH abandoned AS (
                SELECT a."Id" FROM "ConfirmationEmailAttempts" a
                WHERE a."CompletedAtUtc" IS NULL AND a."Outcome" IS NULL
                  AND a."StartedAtUtc" <= statement_timestamp() - {ConfirmationEmailJobProcessor.MaximumLease}
                  AND NOT EXISTS (
                      SELECT FROM "ConfirmationEmailJobs" j
                      WHERE j."Id" = a."JobId" AND j."Status" <> 4)
                ORDER BY a."StartedAtUtc", a."Id"
                LIMIT {options.Value.CleanupBatchSize} FOR UPDATE OF a SKIP LOCKED
            )
            UPDATE "ConfirmationEmailAttempts" a
            SET "Outcome" = {(short)Outcome.DeliveryUnknown}, "CompletedAtUtc" = statement_timestamp()
            FROM abandoned b WHERE a."Id" = b."Id"
              AND a."CompletedAtUtc" IS NULL AND a."Outcome" IS NULL
            """, cancellationToken);
        if (resolved > 0 && db.Database.CurrentTransaction is null)
            ConfirmationEmailMetrics.Completed(Outcome.DeliveryUnknown, recovered: true, count: resolved);
        return resolved;
    }

    public async Task<(int Jobs, int Attempts)> DeleteBatchAsync(CancellationToken cancellationToken)
    {
        var policy = options.Value;
        var completed = TimeSpan.FromDays(policy.CompletedJobRetentionDays);
        var failed = TimeSpan.FromDays(policy.FailedJobRetentionDays);
        var shortest = completed < failed ? completed : failed;
        var attempts = TimeSpan.FromHours(policy.AttemptRetentionHours);

        // The outer time bound can use the completion index even with different retention periods.
        var jobsDeleted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH expired AS (
                SELECT "Id" FROM "ConfirmationEmailJobs"
                WHERE "CompletedAtUtc" < statement_timestamp() - {shortest}
                  AND (("Status" IN (2, 4) AND "CompletedAtUtc" < statement_timestamp() - {completed})
                    OR ("Status" = 3 AND "CompletedAtUtc" < statement_timestamp() - {failed}))
                ORDER BY "CompletedAtUtc", "Id"
                LIMIT {policy.CleanupBatchSize} FOR UPDATE SKIP LOCKED
            )
            DELETE FROM "ConfirmationEmailJobs" j USING expired e WHERE j."Id" = e."Id"
            """, cancellationToken);

        // Each batch statement commits independently in the periodic worker.
        if (db.Database.CurrentTransaction is null)
            ConfirmationEmailMetrics.Removed(jobsDeleted, attempts: false);

        // StartedAtUtc is indexed. Retain from completion as well to cover late recovery,
        // the unknown-delivery cooldown and unfinished attempts (NULL never matches).
        var attemptsDeleted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH expired AS (
                SELECT "Id" FROM "ConfirmationEmailAttempts"
                WHERE "StartedAtUtc" < statement_timestamp() - {attempts}
                  AND "CompletedAtUtc" < statement_timestamp() - {attempts}
                ORDER BY "StartedAtUtc", "Id"
                LIMIT {policy.CleanupBatchSize} FOR UPDATE SKIP LOCKED
            )
            DELETE FROM "ConfirmationEmailAttempts" a USING expired e WHERE a."Id" = e."Id"
            """, cancellationToken);
        if (db.Database.CurrentTransaction is null)
            ConfirmationEmailMetrics.Removed(attemptsDeleted, attempts: true);
        return (jobsDeleted, attemptsDeleted);
    }
}
