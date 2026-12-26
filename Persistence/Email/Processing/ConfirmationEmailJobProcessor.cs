using System.Diagnostics;
using Application.Abstractions.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using Status = Persistence.Email.ConfirmationEmailJobStatus;

namespace Persistence.Email;

public sealed class ConfirmationEmailJobProcessor(ApplicationDbContext db, IConfirmationEmailDelivery delivery,
    ILogger<ConfirmationEmailJobProcessor> logger, IOptions<ConfirmationEmailPolicyOptions> options)
{
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);
    public static TimeSpan MinimumLease => WriteTimeout * 2 + Processing.ConfirmationEmailDelivery.DeliveryTimeout
        + TimeSpan.FromSeconds(10);
    public static TimeSpan MaximumLease { get; } = TimeSpan.FromMinutes(10);

    private sealed record Reservation(Guid Id, Guid? PreviousLock, short Attempts);
    private sealed record QueueSnapshot(long Active, double OldestSeconds, long Notices, double NoticeAge);

    public async Task RecordQueueAsync(CancellationToken stoppingToken)
    {
        if (!ConfirmationEmailMetrics.QueueEnabled)
            return;

        // One snapshot for all gauges, outside the lease and the export callback.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var snapshot = await db.Database.SqlQueryRaw<QueueSnapshot>("""
                SELECT * FROM (
                SELECT count(*) AS "Active",
                    GREATEST(0, extract(epoch FROM statement_timestamp() -
                        (min("CreatedAtUtc") FILTER (WHERE "Status" = 0))))::double precision AS "OldestSeconds"
                FROM "ConfirmationEmailJobs" WHERE "Status" IN (0, 1)) jobs
                CROSS JOIN (
                    SELECT count(*) AS "Notices",
                        GREATEST(0, extract(epoch FROM statement_timestamp() - min("OccurredAtUtc")))::double precision AS "NoticeAge"
                    FROM "SecurityAuditEvents" WHERE "PendingNotification" IS NOT NULL) notices
                """).SingleAsync(budget.Token);
            ConfirmationEmailMetrics.Queue(snapshot.Active, options.Value.MaxActiveJobs, snapshot.OldestSeconds,
                snapshot.Notices, snapshot.NoticeAge);
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Activation queue metrics could not be sampled.");
        }
    }

    public async Task<bool> ProcessNextAsync(TimeSpan lease, CancellationToken stoppingToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lease, MinimumLease);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lease, MaximumLease);
        stoppingToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("Activation delivery requires a scope without a transaction.");

        var lockId = Guid.NewGuid();
        var (reservation, closed) = await ReserveAsync(lockId, lease);
        if (reservation is null)
            return false;

        Count(reservation.PreviousLock.HasValue ? "recovered" : "reserved");
        if (closed is not null)
        {
            if (closed == nameof(Outcome.DeliveryUnknown))
                ConfirmationEmailMetrics.Completed(Outcome.DeliveryUnknown, recovered: true);
            else
                ConfirmationEmailMetrics.Retry(exhausted: true);
            logger.LogWarning("Activation job closed during reservation ({Reason}).", closed);
            Count(closed);
            return true;
        }

        var started = Stopwatch.GetTimestamp();
        Outcome? outcome;
        try
        {
            outcome = await delivery.SendReservedAsync(reservation.Id, lockId, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Delivery only propagates shutdown before starting SMTP.
            outcome = null;
        }

        var status = outcome == Outcome.Deferred ? null : await FinishAsync(reservation, lockId, outcome);
        ConfirmationEmailMetrics.Processing.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        if (outcome == Outcome.Deferred)
            Count("deferred");
        else if (status is null)
        {
            logger.LogWarning("Activation job reservation lost before completion ({Outcome}).", outcome);
            Count("lost");
        }
        else if (status == Status.Failed)
        {
            logger.LogWarning("Activation job failed ({FailureCode}).", outcome);
            Count(outcome.ToString()!);
        }
        else
            Count(status == Status.Pending && outcome.HasValue ? "retry" : status.Value.ToString());
        return true;
    }

    private static void Count(string outcome) =>
        ConfirmationEmailMetrics.Jobs.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    private async Task<Status?> FinishAsync(Reservation reservation, Guid lockId, Outcome? outcome)
    {
        using var budget = new CancellationTokenSource(WriteTimeout);
        var token = budget.Token;
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Lock before reading the clock. A wait must never extend a lease.
        var rows = await db.Set<ConfirmationEmailJob>().FromSqlInterpolated($"""
            SELECT * FROM "ConfirmationEmailJobs" WHERE "Id" = {reservation.Id} FOR UPDATE
            """).AsNoTracking().ToListAsync(token);
        var job = rows.SingleOrDefault();
        if (job is not null && job.Status != Status.Cancelled &&
            (job.Status != Status.Processing || job.LockId != lockId))
            return null;

        // Preserve history after renewal/deletion. An expired owner must leave its
        // unfinished attempt for recovery, even if a late SMTP reply is available.
        var completed = 0;
        if (outcome is { } result && result != Outcome.Ineligible)
        {
            completed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailAttempts"
                SET "CompletedAtUtc" = GREATEST(statement_timestamp(), "StartedAtUtc"), "Outcome" = {(short)result}
                WHERE "Id" = {lockId} AND "JobId" = {reservation.Id}
                  AND "CompletedAtUtc" IS NULL AND "Outcome" IS NULL
                """, token);
        }
        if (job is null or { Status: Status.Cancelled })
        {
            await transaction.CommitAsync(token);
            if (completed == 1 && outcome.HasValue)
                ConfirmationEmailMetrics.Completed(outcome.Value);
            return null;
        }

        var status = outcome switch
        {
            null => Status.Pending,
            Outcome.Accepted => Status.Sent,
            Outcome.Ineligible => Status.Cancelled,
            _ => Status.Failed
        };
        // Lookup failures have no authorized SMTP attempt and cannot fuel an unbounded retry loop.
        var delay = completed == 1 && outcome.HasValue
            ? ConfirmationEmailRetryPolicy.GetDelay(options.Value, outcome.Value, job.AttemptCount)
            : null;
        DateTimeOffset? next = null;
        if (delay.HasValue)
        {
            var now = await db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """)
                .SingleAsync(token);
            if (delay.Value < job.ExpiresAtUtc - now)
            {
                next = now + delay.Value;
                status = Status.Pending;
            }
            else
                status = Status.Cancelled;
        }

        var failure = status == Status.Failed ? outcome.ToString() : null;
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ConfirmationEmailJobs"
            SET "Status" = {(short)status}, "LockId" = NULL, "LockedUntilUtc" = NULL,
                "NextAttemptAtUtc" = GREATEST("NextAttemptAtUtc", {next}),
                "CompletedAtUtc" = CASE WHEN {status != Status.Pending} THEN statement_timestamp() ELSE NULL END,
                "FailureCode" = {failure}
            WHERE "Id" = {reservation.Id} AND "Status" = 1 AND "LockId" = {lockId}
                AND "LockedUntilUtc" > clock_timestamp()
            """, token);
        if (updated != 1)
            return null; // Roll back the attempt update too.

        await transaction.CommitAsync(token);
        if (completed == 1 && outcome.HasValue)
        {
            ConfirmationEmailMetrics.Completed(outcome.Value);
            if (next.HasValue)
                ConfirmationEmailMetrics.Retry(exhausted: false);
            else if (outcome is Outcome.ConnectionFailed or Outcome.TransientFailure &&
                     job.AttemptCount >= options.Value.MaxAttemptsPerJob)
                ConfirmationEmailMetrics.Retry(exhausted: true);
        }
        return status;
    }

    private async Task<(Reservation? Job, string? Closed)> ReserveAsync(Guid lockId, TimeSpan lease)
    {
        using var budget = new CancellationTokenSource(WriteTimeout);
        var token = budget.Token;
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var candidate = await ClaimAsync(lockId, lease, token);
        if (candidate is null)
            return (null, null);

        // Read history in a fresh statement after acquiring the job row lock.
        // Only the previous lease matters, not attempts from earlier retries.
        string? reason = null;
        if (candidate.PreviousLock is { } previous)
        {
            var authorized = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailAttempts"
                SET "CompletedAtUtc" = COALESCE("CompletedAtUtc", GREATEST(statement_timestamp(), "StartedAtUtc")),
                    "Outcome" = COALESCE("Outcome", {(short)Outcome.DeliveryUnknown})
                WHERE "Id" = {previous} AND "JobId" = {candidate.Id}
                """, token);
            if (authorized == 1)
                reason = nameof(Outcome.DeliveryUnknown);
        }

        // The configured limit may have been reduced while this job was waiting.
        if (reason is not null || candidate.Attempts >= options.Value.MaxAttemptsPerJob)
        {
            var closed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs"
                SET "Status" = 3, "FailureCode" = {reason}, "CompletedAtUtc" = statement_timestamp(),
                    "LockId" = NULL, "LockedUntilUtc" = NULL
                WHERE "Id" = {candidate.Id} AND "Status" = 1 AND "LockId" = {lockId}
                    AND "LockedUntilUtc" > clock_timestamp()
                """, token);
            if (closed != 1)
                throw new InvalidOperationException("Activation job reservation lost during recovery.");
            reason ??= "exhausted";
        }
        await transaction.CommitAsync(token);
        return (candidate, reason);
    }

    private async Task<Reservation?> ClaimAsync(Guid lockId, TimeSpan lease, CancellationToken token)
    {
        // Read UPDATE RETURNING directly to keep server error details out of EF query diagnostics.
        const string sql = """
            WITH candidate AS (
                SELECT "Id", "LockId"
                FROM "ConfirmationEmailJobs"
                WHERE ("Status" = 0 AND "NextAttemptAtUtc" <= now())
                    OR ("Status" = 1 AND "LockedUntilUtc" <= now())
                ORDER BY "NextAttemptAtUtc", "CreatedAtUtc", "Id"
                LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE "ConfirmationEmailJobs" AS j
            SET "Status" = 1, "LockId" = @owner, "LockedUntilUtc" = clock_timestamp() + @lease
            FROM candidate AS c
            WHERE j."Id" = c."Id"
            RETURNING j."Id", c."LockId", j."AttemptCount"
            """;
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var command = new NpgsqlCommand(sql, connection)
        {
            CommandTimeout = (int)WriteTimeout.TotalSeconds
        };
        command.Parameters.AddWithValue("owner", lockId);
        command.Parameters.AddWithValue("lease", lease);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new Reservation(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetInt16(2))
            : null;
    }
}
