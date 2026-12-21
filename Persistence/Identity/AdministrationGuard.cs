using Application.Abstractions.Identity;
using Application.Administration;
using Domain.Shared;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Persistence.Identity;

internal sealed class AdministrationGuard(ApplicationDbContext db, IOpenIddictAuthorizationManager grants,
    IOpenIddictTokenManager tokens, ICurrentActor? actor = null)
{
    internal string? Version(string? stamp) => actor is null ? null : EntityTag(stamp);
    internal async Task<T> RunAsync<T>(string action, Guid? target, Guid? role, Func<Task<T>> execute,
        Func<Error, T> failure, CancellationToken ct) where T : Result
    {
        var membership = action is "assign" or "revoke";
        var write = membership || action is "create" or "rename" or "delete";
        var protectedRole = role.HasValue && ProtectedRoles.IsProtected(role.Value);
        if (protectedRole && write && !membership)
            return failure(Error.Forbidden);

        // In the original internal-only deployment there are no HTTP actions or protected grants.
        if (actor is null)
            return protectedRole && write ? failure(Error.Forbidden) : await execute();

        var scope = action switch
        {
            "assign" or "revoke" => "identity.memberships.manage",
            "create" or "rename" or "delete" => "identity.roles.manage",
            "users" or "members" => "identity.users.read",
            _ => "identity.roles.read"
        };
        if (actor.UserId is not Guid id || !actor.HasPermission(scope, write) ||
            action == "members" && !actor.HasPermission("identity.roles.read", false) ||
            membership && id == target)
            return failure(Error.Forbidden);

        await using var transaction = write ? await db.Database.BeginTransactionAsync(ct) : null;
        // Serialize low-volume administrative writes across replicas. Recheck authority after waiting.
        if (write)
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(600, 1)", ct);
            if (!actor.HasPermission(scope, true)) return failure(Error.Forbidden);
        }
        var now = DateTimeOffset.UtcNow;
        var roles = await (from u in db.Users
                           join m in db.UserRoles on u.Id equals m.UserId
                           where u.Id == id && u.EmailConfirmed && u.TwoFactorEnabled && u.PasswordHash != null &&
                                 u.RegistrationExpiresAtUtc == null && (u.LockoutEnd == null || u.LockoutEnd <= now)
                           select m.RoleId).ToListAsync(ct);
        if (!roles.Contains(ProtectedRoles.Root) && !roles.Contains(ProtectedRoles.Admin))
            return failure(Error.Forbidden);
        if (!write) return await execute();
        if (membership)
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

        var wasMember = membership && await db.UserRoles.AnyAsync(m => m.UserId == target && m.RoleId == role, ct);
        var result = await execute();
        if (!result.IsSuccess) return result;
        if (membership && wasMember != (action == "assign"))
        {
            await grants.RevokeBySubjectAsync(target!.Value.ToString(), ct);
            await tokens.RevokeBySubjectAsync(target.Value.ToString(), ct);
        }
        db.Add(new SecurityAuditEvent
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
