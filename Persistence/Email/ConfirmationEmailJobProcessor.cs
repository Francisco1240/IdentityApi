using System.Diagnostics;
using System.Diagnostics.Metrics;
using Application.Abstractions.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;

namespace Persistence.Email;

public sealed class ConfirmationEmailJobProcessor(ApplicationDbContext db, IConfirmationEmailDelivery delivery,
    ILogger<ConfirmationEmailJobProcessor> logger)
{
    private static readonly Meter Meter = new("IdentityApi.Activation");
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("identity.activation.jobs");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("identity.activation.processing", "s");
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);
    public static TimeSpan MinimumLease => WriteTimeout * 2 + Identity.ConfirmationEmailDelivery.DeliveryTimeout
        + TimeSpan.FromSeconds(10);

    private sealed record Reservation(Guid Id, bool Recovered);

    public async Task<bool> ProcessNextAsync(TimeSpan lease, CancellationToken stoppingToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lease, MinimumLease);
        stoppingToken.ThrowIfCancellationRequested();
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("Activation delivery requires a scope without a transaction.");

        var lockId = Guid.NewGuid();
        var reservation = await ReserveAsync(lockId, lease);
        if (reservation is null)
            return false;

        var started = Stopwatch.GetTimestamp();
        Count(reservation.Recovered ? "recovered" : "reserved");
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

        if (outcome == Outcome.Deferred)
        {
            Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
            Count("deferred");
            return true;
        }

        var status = outcome switch
        {
            null => ConfirmationEmailJobStatus.Pending,
            Outcome.Accepted => ConfirmationEmailJobStatus.Sent,
            Outcome.Ineligible => ConfirmationEmailJobStatus.Cancelled,
            _ => ConfirmationEmailJobStatus.Failed
        };
        var failure = status == ConfirmationEmailJobStatus.Failed ? outcome.ToString() : null;

        // The scope owns no open transaction. Persist even when the host is stopping.
        using var finish = new CancellationTokenSource(WriteTimeout);
        // Complete the historical attempt even if renewal or deletion superseded the job.
        var attemptOutcome = outcome is null or Outcome.Ineligible ? (short?)null : (short)outcome.Value;
        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH completed AS (
                UPDATE "ConfirmationEmailAttempts"
                SET "CompletedAtUtc" = GREATEST(statement_timestamp(), "StartedAtUtc"), "Outcome" = {attemptOutcome}
                WHERE "Id" = {lockId} AND "JobId" = {reservation.Id} AND "CompletedAtUtc" IS NULL
                  AND {attemptOutcome.HasValue}
            )
            UPDATE "ConfirmationEmailJobs"
            SET "Status" = {(short)status}, "LockId" = NULL, "LockedUntilUtc" = NULL,
                "CompletedAtUtc" = CASE WHEN {outcome.HasValue} THEN now() ELSE NULL END,
                "FailureCode" = {failure}
            WHERE "Id" = {reservation.Id} AND "Status" = 1 AND "LockId" = {lockId} AND "LockedUntilUtc" > now()
            """, finish.Token);
        Duration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        if (updated == 0)
            logger.LogWarning("Activation job reservation lost before completion ({Outcome}).", outcome);
        if (failure is not null)
            logger.LogWarning("Activation job failed ({FailureCode}).", failure);
        Count(updated == 0 ? "lost" : failure ?? status.ToString());
        return true;
    }

    private static void Count(string outcome) =>
        Events.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    private async Task<Reservation?> ReserveAsync(Guid lockId, TimeSpan lease)
    {
        // Finish an already started claim even during shutdown so we can release it.
        using var budget = new CancellationTokenSource(WriteTimeout);
        // Read UPDATE RETURNING directly. EF query iteration can log a server exception
        // with its original message if the reservation write is rejected.
        const string sql = """
            WITH candidate AS (
                SELECT "Id", "Status" = 1 AS "Recovered"
                FROM "ConfirmationEmailJobs"
                WHERE ("Status" = 0 AND "NextAttemptAtUtc" <= now())
                    OR ("Status" = 1 AND "LockedUntilUtc" <= now())
                ORDER BY "NextAttemptAtUtc", "CreatedAtUtc", "Id"
                LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE "ConfirmationEmailJobs" AS j
            SET "Status" = 1, "LockId" = @owner, "LockedUntilUtc" = now() + @lease
            FROM candidate AS c
            WHERE j."Id" = c."Id"
            RETURNING j."Id", c."Recovered"
            """;
        await db.Database.OpenConnectionAsync(budget.Token);
        try
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            await using var command = new NpgsqlCommand(sql, connection)
            {
                CommandTimeout = (int)WriteTimeout.TotalSeconds
            };
            command.Parameters.AddWithValue("owner", lockId);
            command.Parameters.AddWithValue("lease", lease);
            await using var reader = await command.ExecuteReaderAsync(budget.Token);
            return await reader.ReadAsync(budget.Token)
                ? new Reservation(reader.GetGuid(0), reader.GetBoolean(1))
                : null;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
