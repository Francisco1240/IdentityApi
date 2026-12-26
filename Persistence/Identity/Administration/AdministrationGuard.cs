using System.Diagnostics;
using Application.Abstractions.Identity;
using Application.Administration;
using Domain.Shared;
using Microsoft.EntityFrameworkCore;
using Application.Abstractions.Email;
using Persistence.Email;

namespace Persistence.Identity.Administration;

internal enum AdminOperation
{
    Unknown, ListUsers, UserDetails, Members, ListRoles, RoleDetails,
    Create, Rename, Delete, Assign, Revoke, Suspend, Reactivate, Unlock, RevokeSessions
}

internal readonly record struct AdministrationState(ApplicationUser? Account, ApplicationRole? Role, bool WasMember);

internal sealed class AdministrationGuard(ApplicationDbContext db, SessionRevocationService revocations,
    SecurityMail mail, ICurrentActor? actor = null)
{
    // Audit identifiers are persisted and must remain stable across enum renames.
    internal static (string? Scope, string? Audit) Policy(AdminOperation operation) => operation switch
    {
        AdminOperation.ListUsers or AdminOperation.UserDetails or AdminOperation.Members => (AdministrationScopes.ReadUsers, null),
        AdminOperation.ListRoles or AdminOperation.RoleDetails => (AdministrationScopes.ReadRoles, null),
        AdminOperation.Create => (AdministrationScopes.ManageRoles, "create"),
        AdminOperation.Rename => (AdministrationScopes.ManageRoles, "rename"),
        AdminOperation.Delete => (AdministrationScopes.ManageRoles, "delete"),
        AdminOperation.Assign => (AdministrationScopes.ManageMembers, "assign"),
        AdminOperation.Revoke => (AdministrationScopes.ManageMembers, "revoke"),
        AdminOperation.Suspend => (AdministrationScopes.Suspend, "suspend"),
        AdminOperation.Reactivate => (AdministrationScopes.Suspend, "reactivate"),
        AdminOperation.Unlock => (AdministrationScopes.Unlock, "unlock"),
        AdminOperation.RevokeSessions => (AdministrationScopes.RevokeSessions, "revoke.sessions"),
        _ => default
    };

    internal async Task<T> RunAsync<T>(AdminOperation operation, Guid? target, Guid? role, Func<AdministrationState, Task<T>> execute,
        Func<Error, T> failure, CancellationToken ct) where T : Result
    {
        var (scope, audit) = Policy(operation);
        var write = audit != null;
        var membership = operation is AdminOperation.Assign or AdminOperation.Revoke;
        var lifecycle = operation is AdminOperation.Suspend or AdminOperation.Reactivate or AdminOperation.Unlock or AdminOperation.RevokeSessions;
        var protectedRole = role.HasValue && ProtectedRoles.IsProtected(role.Value);
        if (scope is null || actor?.UserId is not Guid id || !actor.HasPermission(scope, write) ||
            (operation is AdminOperation.UserDetails or AdminOperation.Members) && !actor.HasPermission(AdministrationScopes.ReadRoles, false) ||
            protectedRole && write && !membership || (membership || lifecycle) && id == target)
            return failure(Error.Forbidden);

        var memberships = db.UserRoles.Where(m => m.UserId == id &&
            (m.RoleId == ProtectedRoles.Root || m.RoleId == ProtectedRoles.Admin));
        if (audit is null)
        {
            // Check account and membership in a single snapshot, without tracking the actor.
            var reader = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id && memberships.Any(), ct);
            return reader != null && AccountEligibility.CanAdminister(reader) ? await execute(default) : failure(Error.Forbidden);
        }

        long acquired = 0;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // Serialize low-volume administrative writes across replicas. Recheck authority after waiting.
            ApplicationUser? account = null;
            ApplicationRole? current = null;
            var waiting = Stopwatch.GetTimestamp();
            try
            {
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(600, 1)", ct);
                acquired = Stopwatch.GetTimestamp();
            }
            finally
            {
                SecurityMetrics.AdminWait.Record(Stopwatch.GetElapsedTime(waiting).TotalSeconds);
            }
            if (await revocations.LockAsync(id, ct) is not { } acting || !AccountEligibility.CanAdminister(acting))
                return failure(Error.Forbidden);
            if ((membership || lifecycle) && target.HasValue)
                account = await revocations.LockAsync(target.Value, ct);
            if (!actor.HasPermission(scope, true) || !await revocations.ValidTokenAsync(id, actor.GrantId, actor.TokenId, ct))
                return failure(Error.Forbidden);
            var roles = await memberships.Select(m => m.RoleId).ToListAsync(ct);
            if (roles.Count == 0)
                return failure(Error.Forbidden);
            if (membership || lifecycle)
            {
                var root = roles.Contains(ProtectedRoles.Root);
                if (!root && (protectedRole || await db.UserRoles.AnyAsync(m => m.UserId == target &&
                        (m.RoleId == ProtectedRoles.Root || m.RoleId == ProtectedRoles.Admin), ct)))
                    return failure(Error.Forbidden);
                if (protectedRole && operation == AdminOperation.Assign &&
                    (account is not { TwoFactorEnabled: true } || account.LockoutEnd > DateTimeOffset.UtcNow))
                    return failure(Error.Forbidden);
                // Self-changes were rejected above. For protected grants the actor must
                // be a different operational root, so a successful revocation leaves one.
            }
            if (operation is AdminOperation.Rename or AdminOperation.Delete)
            {
                if (string.IsNullOrEmpty(actor.IfMatch)) return failure(AdministrationErrors.PreconditionRequired);
                current = await db.Roles.FromSql($"""SELECT * FROM "AspNetRoles" WHERE "Id" = {role} FOR UPDATE""")
                    .AsNoTracking().SingleOrDefaultAsync(ct);
                if (current is null) return failure(AdministrationErrors.RoleMissing);
                if (actor.IfMatch != EntityTag(current.ConcurrencyStamp)) return failure(AdministrationErrors.Stale);
            }

            if (membership)
            {
                // Identity resolves by name. Pin that mapping before observing membership.
                current = await db.Roles.FromSql($"""SELECT * FROM "AspNetRoles" WHERE "Id" = {role} FOR SHARE""")
                    .AsNoTracking().SingleOrDefaultAsync(ct);
                if (current is null) return failure(AdministrationErrors.RoleMissing);
            }

            var wasSuspended = account?.SuspendedAtUtc != null;
            var wasMember = membership && await db.UserRoles.AnyAsync(m => m.UserId == target && m.RoleId == role, ct);
            var result = await execute(new(account, current, wasMember));
            if (!result.IsSuccess) return result;
            var notice = operation switch
            {
                AdminOperation.Suspend when account!.SuspendedAtUtc != null && !wasSuspended => EmailPurpose.AccountSuspended,
                AdminOperation.Reactivate when wasSuspended => EmailPurpose.AccountReactivated,
                AdminOperation.RevokeSessions => EmailPurpose.SessionsRevoked,
                _ => (EmailPurpose?)null
            };
            if (notice.HasValue)
                mail.Notify(target!.Value, account!.Email!, audit, notice.Value, id, actor.ClientId!);
            else db.Add(new SecurityAuditEvent
            {
                Action = membership && wasMember == (operation == AdminOperation.Assign) ? audit + ".unchanged" : audit,
                ActorId = id, Client = actor.ClientId!, UserId = target,
                RoleId = result is Result<RoleDto> created ? created.Value.Id : role
            });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return result;
        }
        finally
        {
            // The transaction has committed or been disposed, including early returns.
            if (acquired != 0) SecurityMetrics.AdminHeld.Record(Stopwatch.GetElapsedTime(acquired).TotalSeconds);
        }
    }

    internal static string EntityTag(string? stamp) =>
        "\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(stamp ?? ""))) + "\"";
}
