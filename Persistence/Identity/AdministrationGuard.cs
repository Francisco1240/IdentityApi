using Application.Abstractions.Identity;
using Application.Administration;
using Domain.Shared;
using Microsoft.EntityFrameworkCore;
using Application.Abstractions.Email;
using Persistence.Email;

namespace Persistence.Identity;

internal sealed class AdministrationGuard(ApplicationDbContext db, SessionRevocationService revocations,
    SecurityMail mail, ICurrentActor? actor = null)
{
    internal string? Version(string? stamp) => actor is null ? null : EntityTag(stamp);
    internal async Task<T> RunAsync<T>(string action, Guid? target, Guid? role, Func<Task<T>> execute,
        Func<Error, T> failure, CancellationToken ct) where T : Result
    {
        var membership = action is "assign" or "revoke";
        var lifecycle = action is "suspend" or "reactivate" or "unlock" or "revoke.sessions";
        var write = lifecycle || membership || action is "create" or "rename" or "delete";
        var protectedRole = role.HasValue && ProtectedRoles.IsProtected(role.Value);
        if (protectedRole && write && !membership)
            return failure(Error.Forbidden);

        // In the original internal-only deployment there are no HTTP actions or protected grants.
        if (actor is null)
            return lifecycle || protectedRole && write ? failure(Error.Forbidden) : await execute();

        var scope = action switch
        {
            "suspend" or "reactivate" => "identity.users.suspend",
            "unlock" => "identity.users.unlock",
            "revoke.sessions" => "identity.users.sessions.revoke",
            "assign" or "revoke" => "identity.memberships.manage",
            "create" or "rename" or "delete" => "identity.roles.manage",
            "users" or "members" => "identity.users.read",
            _ => "identity.roles.read"
        };
        if (actor.UserId is not Guid id || !actor.HasPermission(scope, write) ||
            action == "members" && !actor.HasPermission("identity.roles.read", false) ||
            (membership || lifecycle) && id == target)
            return failure(Error.Forbidden);

        await using var transaction = write ? await db.Database.BeginTransactionAsync(ct) : null;
        // Serialize low-volume administrative writes across replicas. Recheck authority after waiting.
        ApplicationUser? account = null;
        if (write)
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(600, 1)", ct);
            if (await revocations.LockAsync(id, ct) is not { } acting || !AccountEligibility.CanSignIn(acting))
                return failure(Error.Forbidden);
            if ((membership || lifecycle) && target.HasValue)
                account = await revocations.LockAsync(target.Value, ct);
            if (!actor.HasPermission(scope, true) || !await revocations.ValidTokenAsync(id, actor.GrantId, actor.TokenId, ct))
                return failure(Error.Forbidden);
        }
        var now = DateTimeOffset.UtcNow;
        var roles = await (from u in db.Users
                           join m in db.UserRoles on u.Id equals m.UserId
                           where u.Id == id && u.EmailConfirmed && u.TwoFactorEnabled && u.PasswordHash != null &&
                                 u.RegistrationExpiresAtUtc == null && u.SuspendedAtUtc == null && (!u.LockoutEnabled || u.LockoutEnd == null || u.LockoutEnd <= now)
                           select m.RoleId).ToListAsync(ct);
        if (!roles.Contains(ProtectedRoles.Root) && !roles.Contains(ProtectedRoles.Admin))
            return failure(Error.Forbidden);
        if (!write) return await execute();
        if (membership || lifecycle)
        {
            var root = roles.Contains(ProtectedRoles.Root);
            if (!root && (protectedRole || await db.UserRoles.AnyAsync(m => m.UserId == target &&
                    (m.RoleId == ProtectedRoles.Root || m.RoleId == ProtectedRoles.Admin), ct)))
                return failure(Error.Forbidden);
            if (protectedRole && action == "assign" && !await db.Users.AnyAsync(u => u.Id == target &&
                    u.TwoFactorEnabled && (u.LockoutEnd == null || u.LockoutEnd <= now), ct))
                return failure(Error.Forbidden);
            // Self-changes were rejected above. For protected grants the actor must
            // be a different operational root, so a successful revocation leaves one.
        }
        if (action is "rename" or "delete")
        {
            if (string.IsNullOrEmpty(actor.IfMatch)) return failure(AdministrationErrors.PreconditionRequired);
            var current = await db.Roles.FromSql($"""SELECT * FROM "AspNetRoles" WHERE "Id" = {role} FOR UPDATE""")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            if (current is null) return failure(AdministrationErrors.RoleMissing);
            if (actor.IfMatch != EntityTag(current.ConcurrencyStamp)) return failure(AdministrationErrors.Stale);
        }

        var wasSuspended = account?.SuspendedAtUtc != null;
        var wasMember = membership && await db.UserRoles.AnyAsync(m => m.UserId == target && m.RoleId == role, ct);
        var result = await execute();
        if (!result.IsSuccess) return result;
        if (membership && wasMember != (action == "assign"))
        {
            var changed = await revocations.LockAsync(target!.Value, ct);
            await revocations.RevokeAllAsync(changed!, "membership", ct);
        }
        var notice = action switch
        {
            "suspend" when account!.SuspendedAtUtc != null && !wasSuspended => EmailPurpose.AccountSuspended,
            "reactivate" when wasSuspended => EmailPurpose.AccountReactivated,
            "revoke.sessions" => EmailPurpose.SessionsRevoked,
            _ => (EmailPurpose?)null
        };
        if (notice.HasValue)
            mail.Notify(target!.Value, account!.Email!, action, notice.Value, id, actor.ClientId!);
        else db.Add(new SecurityAuditEvent
        {
            Action = membership && wasMember == (action == "assign") ? action + ".unchanged" : action,
            ActorId = id, Client = actor.ClientId!, UserId = target,
            RoleId = result is Result<RoleDto> created ? created.Value.Id : role
        });
        await db.SaveChangesAsync(ct);
        await transaction!.CommitAsync(ct);
        return result;
    }

    internal static string EntityTag(string? stamp) =>
        "\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(stamp ?? ""))) + "\"";
}
