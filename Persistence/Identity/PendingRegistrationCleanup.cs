using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Persistence.Identity;

public sealed class PendingRegistrationCleanup(ApplicationDbContext db, TimeProvider clock,
    IOptions<RegistrationOptions> options)
{
    public Task<int> DeleteBatchAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        // Recheck the state in the DELETE predicate, including associations with cascading FKs.
        var expired = db.Users.Where(u => u.RegistrationExpiresAtUtc <= now &&
            !u.EmailConfirmed && u.PasswordHash == null &&
            !db.UserRoles.Any(r => r.UserId == u.Id) && !db.UserClaims.Any(c => c.UserId == u.Id) &&
            !db.UserLogins.Any(l => l.UserId == u.Id) && !db.UserTokens.Any(t => t.UserId == u.Id));
        var ids = expired.OrderBy(u => u.RegistrationExpiresAtUtc).ThenBy(u => u.Id)
            .Take(options.Value.CleanupBatchSize).Select(u => u.Id);
        return expired.Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync(cancellationToken);
    }
}
