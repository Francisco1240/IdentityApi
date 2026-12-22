using System.Data;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace Persistence.Email;

public interface IConfirmationEmailAdmission
{
    // The caller owns the transaction through the user and job writes. Null means full.
    Task<IDbContextTransaction?> TryBeginAsync(CancellationToken cancellationToken);
}

internal sealed class ConfirmationEmailAdmission(ApplicationDbContext db,
    IOptions<ConfirmationEmailPolicyOptions> options) : IConfirmationEmailAdmission
{
    internal static async Task LockProducersAsync(ApplicationDbContext context, CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        await context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(45455, 4)", cancellationToken);
        ConfirmationEmailMetrics.ProducerWait.Record(Stopwatch.GetElapsedTime(start).TotalSeconds);
    }

    // Called under the producer lock. Reserve the last available slot for an outstanding alert.
    internal static Task<bool> FullAsync(ApplicationDbContext db, int capacity, int needed, bool notification,
        CancellationToken ct) => db.Database.SqlQuery<bool>($"""
            SELECT (SELECT count(*) FROM "ConfirmationEmailJobs" WHERE "Status" IN (0, 1)) + {needed}
                + CASE WHEN NOT {notification} AND EXISTS (
                    SELECT FROM "SecurityAuditEvents" e JOIN "AspNetUsers" u ON u."Id" = e."UserId"
                    WHERE e."PendingNotification" IS NOT NULL
                ) THEN 1 ELSE 0 END > {capacity} AS "Value"
            """).SingleAsync(ct);

    public async Task<IDbContextTransaction?> TryBeginAsync(CancellationToken cancellationToken)
    {
        var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            // Only producers increase the active count. Read a fresh snapshot after waiting
            // for the preceding producer, before any account or recipient lookup.
            await LockProducersAsync(db, cancellationToken);
            if (!await FullAsync(db, options.Value.MaxActiveJobs, 1, false, cancellationToken))
                return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }

        await transaction.DisposeAsync();
        return null;
    }
}
