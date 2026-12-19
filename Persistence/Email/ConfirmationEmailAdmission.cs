using System.Data;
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
    internal static Task LockProducersAsync(ApplicationDbContext context, CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(45455, 4)", cancellationToken);

    public async Task<IDbContextTransaction?> TryBeginAsync(CancellationToken cancellationToken)
    {
        var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        try
        {
            // Only producers increase the active count. Read a fresh snapshot after waiting
            // for the preceding producer, before any account or recipient lookup.
            await LockProducersAsync(db, cancellationToken);
            var full = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1 FROM "ConfirmationEmailJobs" WHERE "Status" IN (0, 1)
                    OFFSET {options.Value.MaxActiveJobs - 1}
                ) AS "Value"
                """).SingleAsync(cancellationToken);
            if (!full)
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
