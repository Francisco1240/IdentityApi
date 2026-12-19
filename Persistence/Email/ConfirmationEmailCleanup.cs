using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Persistence.Email;

public sealed class ConfirmationEmailCleanup(ApplicationDbContext db, IOptions<ConfirmationEmailPolicyOptions> options)
{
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
        return (jobsDeleted, attemptsDeleted);
    }
}
