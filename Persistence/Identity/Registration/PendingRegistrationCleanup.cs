using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Persistence.Email;

namespace Persistence.Identity;

public sealed class PendingRegistrationCleanup(ApplicationDbContext db, TimeProvider clock,
    IOptions<RegistrationOptions> options)
{
    public async Task<int> DeleteBatchAsync(CancellationToken cancellationToken)
    {
        // A resend can hold a user lock across expiry. Wait for its insert to commit
        // before taking the DELETE snapshot, or the cascade could remove a new job.
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken)
            : null;
        await ConfirmationEmailAdmission.LockProducersAsync(db, cancellationToken);
        var now = clock.GetUtcNow();
        // Recheck the state in the DELETE predicate, including associations with cascading FKs.
        var expired = db.Users.Where(u => u.RegistrationExpiresAtUtc <= now &&
            !u.EmailConfirmed && u.PasswordHash == null &&
            !db.Set<ConfirmationEmailJob>().Any(j => j.UserId == u.Id &&
                (j.Status == ConfirmationEmailJobStatus.Pending || j.Status == ConfirmationEmailJobStatus.Processing)) &&
            !db.UserRoles.Any(r => r.UserId == u.Id) && !db.UserClaims.Any(c => c.UserId == u.Id) &&
            !db.UserLogins.Any(l => l.UserId == u.Id) && !db.UserTokens.Any(t => t.UserId == u.Id));
        var ids = expired.OrderBy(u => u.RegistrationExpiresAtUtc).ThenBy(u => u.Id)
            .Take(options.Value.CleanupBatchSize).Select(u => u.Id);
        var deleted = await expired.Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return deleted;
    }
}
