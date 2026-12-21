using Application.Abstractions.Identity;
using Application.Administration;
using Application.Shared;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static Persistence.Identity.AdministrationStore;

namespace Persistence.Identity;

internal sealed class UserAdministration(ApplicationDbContext db, AdministrationGuard guard, UserManager<ApplicationUser> users,
    TimeProvider clock, SessionRevocationService revocations)
    : IUserAdministration
{
    private IQueryable<UserSummary> Summaries(IQueryable<ApplicationUser> source)
    {
        var now = clock.GetUtcNow();
        return source.AsNoTracking().OrderBy(u => u.NormalizedEmail).ThenBy(u => u.Id)
            .Select(u => new UserSummary(u.Id, u.Email, u.EmailConfirmed,
                u.EmailConfirmed && u.PasswordHash != null && u.PasswordHash != "" && u.RegistrationExpiresAtUtc == null
                    ? u.SuspendedAtUtc != null ? RegistrationState.Suspended :
                        u.LockoutEnabled && u.LockoutEnd > now ? RegistrationState.Locked : RegistrationState.Active
                    : !u.EmailConfirmed && u.PasswordHash == null && u.RegistrationExpiresAtUtc != null
                        ? u.RegistrationExpiresAtUtc > now ? RegistrationState.Pending : RegistrationState.Expired
                        : RegistrationState.Inactive));
    }

    public Task<Result<PagedResult<UserSummary>>> GetUsersAsync(int page, int pageSize, CancellationToken token) =>
        ExecuteAsync(guard, "users", null, null, async () => Result.Success(await Summaries(users.Users).PageAsync(page, pageSize, token)),
            Result.Failure<PagedResult<UserSummary>>, token);

    public Task<Result<PagedResult<UserSummary>>> GetUsersByRoleAsync(Guid roleId, int page, int pageSize,
        CancellationToken token) =>
        ExecuteAsync(guard, "members", null, roleId, async () =>
        {
            if (!await db.Roles.AnyAsync(r => r.Id == roleId, token))
                return Result.Failure<PagedResult<UserSummary>>(AdministrationErrors.RoleMissing);

            var members = users.Users.Where(u => db.UserRoles.Any(m => m.UserId == u.Id && m.RoleId == roleId));
            return Result.Success(await Summaries(members).PageAsync(page, pageSize, token));
        }, Result.Failure<PagedResult<UserSummary>>, token);

    public Task<Result<UserDetails>> GetUserByIdAsync(Guid userId, CancellationToken token) =>
        ExecuteAsync(guard, "users", userId, null, async () =>
        {
            var user = await Summaries(users.Users.Where(u => u.Id == userId)).SingleOrDefaultAsync(token);
            if (user is null)
                return Result.Failure<UserDetails>(AdministrationErrors.UserMissing);

            var roles = await db.Roles.AsNoTracking()
                .Where(r => db.UserRoles.Any(m => m.UserId == userId && m.RoleId == r.Id))
                .OrderBy(r => r.NormalizedName).ThenBy(r => r.Id)
                .Select(r => new RoleDto(r.Id, r.Name!)).ToListAsync(token);
            return Result.Success(new UserDetails(user, roles));
        }, Result.Failure<UserDetails>, token);

    public Task<Result> ManageAccountAsync(Guid userId, AccountOperation operation, CancellationToken token)
    {
        var action = operation switch
        {
            AccountOperation.Suspend => "suspend",
            AccountOperation.Reactivate => "reactivate",
            AccountOperation.Unlock => "unlock",
            AccountOperation.RevokeSessions => "revoke.sessions",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        return ExecuteAsync(guard, action, userId, null, async () =>
        {
            // The guard already locked and refreshed this row.
            var user = await db.Users.FindAsync([userId], token);
            if (user is null) return Result.Failure(AdministrationErrors.UserMissing);
            if (!AccountEligibility.Activated(user)) return Result.Failure(AdministrationErrors.InactiveUser);
            if (operation == AccountOperation.Unlock)
            {
                if (user.LockoutEnabled && !(await users.SetLockoutEndDateAsync(user, null)).Succeeded ||
                    !(await users.ResetAccessFailedCountAsync(user)).Succeeded)
                    return Result.Failure(Error.Conflict);
                return Result.Success();
            }
            if (operation != AccountOperation.RevokeSessions)
            {
                var suspend = operation == AccountOperation.Suspend;
                if (suspend == user.SuspendedAtUtc.HasValue) return Result.Success();
                user.SuspendedAtUtc = suspend ? clock.GetUtcNow() : null;
            }
            await revocations.RevokeAllAsync(user, action, token);
            return Result.Success();
        }, Result.Failure, token);
    }

    public Task<Result> AssignRoleAsync(Guid userId, Guid roleId, CancellationToken token) =>
        ChangeMembershipAsync(userId, roleId, assign: true, token);

    public Task<Result> RevokeRoleAsync(Guid userId, Guid roleId, CancellationToken token) =>
        ChangeMembershipAsync(userId, roleId, assign: false, token);

    private Task<Result> ChangeMembershipAsync(Guid userId, Guid roleId, bool assign, CancellationToken token) =>
        ExecuteAsync(guard, assign ? "assign" : "revoke", userId, roleId, async () =>
        {
            if (db.ChangeTracker.HasChanges())
                return Result.Failure(Error.Conflict);

            await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(token) : null;
            // Identity resolves membership by name. Pin that mapping before locking the user.
            var role = await db.Roles.FromSql($"""SELECT * FROM "AspNetRoles" WHERE "Id" = {roleId} FOR SHARE""")
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (role is null)
                return Result.Failure(AdministrationErrors.RoleMissing);
            if (string.IsNullOrWhiteSpace(role.Name) || users.NormalizeName(role.Name) != role.NormalizedName)
                return Result.Failure(AdministrationErrors.Failed);

            if (db.Users.Local.FindEntry(userId) is { } tracked)
                tracked.State = EntityState.Detached;
            DetachMembership(userId, roleId);
            var user = await db.Users.FromSql($"""SELECT * FROM "AspNetUsers" WHERE "Id" = {userId} FOR UPDATE""")
                .SingleOrDefaultAsync(token);
            if (user is null)
                return Result.Failure(AdministrationErrors.UserMissing);

            try
            {
                if (assign && !AccountEligibility.Active(user))
                    return Result.Failure(AdministrationErrors.InactiveUser);

                var member = await db.UserRoles.AnyAsync(m => m.UserId == userId && m.RoleId == roleId, token);
                if (member == assign)
                    return Result.Success();

                token.ThrowIfCancellationRequested();
                var result = assign
                    ? await users.AddToRoleAsync(user, role.Name)
                    : await users.RemoveFromRoleAsync(user, role.Name);
                if (!result.Succeeded)
                    return Result.Failure(Failure(result));

                if (transaction is not null) await transaction.CommitAsync(token);
                return Result.Success();
            }
            finally
            {
                // A failed Identity save must not leak a staged membership into a later save.
                DetachMembership(userId, roleId);
                db.Entry(user).State = EntityState.Detached;
            }
        }, Result.Failure, token);

    private void DetachMembership(Guid userId, Guid roleId)
    {
        if (db.UserRoles.Local.FindEntryUntyped([userId, roleId]) is { } entry)
            entry.State = EntityState.Detached;
    }
}
