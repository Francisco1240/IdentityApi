using Application.Abstractions.Identity;
using Application.Administration;
using Application.Shared;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static Persistence.Identity.Administration.AdministrationStore;

namespace Persistence.Identity.Administration;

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
        ExecuteAsync(guard, AdminOperation.ListUsers, null, null, async _ => Result.Success(await Summaries(users.Users).PageAsync(page, pageSize, token)),
            Result.Failure<PagedResult<UserSummary>>, token);

    public Task<Result<PagedResult<UserSummary>>> GetUsersByRoleAsync(Guid roleId, int page, int pageSize,
        CancellationToken token) =>
        ExecuteAsync(guard, AdminOperation.Members, null, roleId, async _ =>
        {
            if (!await db.Roles.AnyAsync(r => r.Id == roleId, token))
                return Result.Failure<PagedResult<UserSummary>>(AdministrationErrors.RoleMissing);

            var members = users.Users.Where(u => db.UserRoles.Any(m => m.UserId == u.Id && m.RoleId == roleId));
            return Result.Success(await Summaries(members).PageAsync(page, pageSize, token));
        }, Result.Failure<PagedResult<UserSummary>>, token);

    public Task<Result<UserDetails>> GetUserByIdAsync(Guid userId, CancellationToken token) =>
        ExecuteAsync(guard, AdminOperation.UserDetails, userId, null, async _ =>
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
            AccountOperation.Suspend => AdminOperation.Suspend,
            AccountOperation.Reactivate => AdminOperation.Reactivate,
            AccountOperation.Unlock => AdminOperation.Unlock,
            AccountOperation.RevokeSessions => AdminOperation.RevokeSessions,
            _ => AdminOperation.Unknown
        };
        return ExecuteAsync(guard, action, userId, null, async state =>
        {
            var user = state.Account;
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
            await revocations.RevokeAllAsync(user, AdministrationGuard.Policy(action).Audit!, token);
            return Result.Success();
        }, Result.Failure, token);
    }

    public Task<Result> AssignRoleAsync(Guid userId, Guid roleId, CancellationToken token) =>
        ChangeMembershipAsync(userId, roleId, assign: true, token);

    public Task<Result> RevokeRoleAsync(Guid userId, Guid roleId, CancellationToken token) =>
        ChangeMembershipAsync(userId, roleId, assign: false, token);

    private Task<Result> ChangeMembershipAsync(Guid userId, Guid roleId, bool assign, CancellationToken token) =>
        ExecuteAsync(guard, assign ? AdminOperation.Assign : AdminOperation.Revoke, userId, roleId, async state =>
        {
            if (db.ChangeTracker.HasChanges())
                return Result.Failure(Error.Conflict);

            var role = state.Role!;
            if (string.IsNullOrWhiteSpace(role.Name) || users.NormalizeName(role.Name) != role.NormalizedName)
                return Result.Failure(AdministrationErrors.Failed);

            var user = state.Account;
            if (user is null)
                return Result.Failure(AdministrationErrors.UserMissing);

            DetachMembership(userId, roleId);
            try
            {
                if (assign && !AccountEligibility.Active(user))
                    return Result.Failure(AdministrationErrors.InactiveUser);

                if (state.WasMember == assign)
                    return Result.Success();

                token.ThrowIfCancellationRequested();
                var result = assign
                    ? await users.AddToRoleAsync(user, role.Name)
                    : await users.RemoveFromRoleAsync(user, role.Name);
                if (!result.Succeeded)
                    return Result.Failure(Failure(result));

                await revocations.RevokeAllAsync(user, "membership", token);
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
