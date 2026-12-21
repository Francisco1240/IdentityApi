using Application.Abstractions.Identity;
using Application.Administration;
using Application.Shared;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static Persistence.Identity.AdministrationStore;

namespace Persistence.Identity;

internal sealed class RoleAdministration(ApplicationDbContext db, AdministrationGuard guard, RoleManager<ApplicationRole> roles)
    : IRoleAdministration
{
    public Task<Result<PagedResult<RoleDto>>> GetRolesAsync(int page, int pageSize, CancellationToken token) =>
        ExecuteAsync(guard, "roles", null, null, async () => Result.Success(await roles.Roles.AsNoTracking()
            .OrderBy(r => r.NormalizedName).ThenBy(r => r.Id)
            .Select(r => new RoleDto(r.Id, r.Name!)).PageAsync(page, pageSize, token)),
            Result.Failure<PagedResult<RoleDto>>, token);

    public Task<Result<RoleDto>> GetRoleByIdAsync(Guid roleId, CancellationToken token) =>
        ExecuteAsync(guard, "roles", null, roleId, async () =>
        {
            var role = await roles.Roles.AsNoTracking().Where(r => r.Id == roleId)
                .Select(r => new { r.Id, r.Name, r.ConcurrencyStamp }).SingleOrDefaultAsync(token);
            return role is null ? Result.Failure<RoleDto>(AdministrationErrors.RoleMissing) : Result.Success(new RoleDto(role.Id, role.Name!) { ETag = guard.Version(role.ConcurrencyStamp) });
        }, Result.Failure<RoleDto>, token);

    private bool ValidNormalizedName(string name)
    {
        try
        {
            return roles.NormalizeKey(name) is { Length: > 0 and <= 256 };
        }
        catch (ArgumentException)
        {
            // Malformed UTF-16 cannot be normalized.
            return false;
        }
    }

    public Task<Result<RoleDto>> CreateRoleAsync(string name, CancellationToken token) =>
        ExecuteAsync(guard, "create", null, null, async () =>
        {
            if (ProtectedRoles.Reserved(name)) return Result.Failure<RoleDto>(Error.Forbidden);
            if (!ValidNormalizedName(name))
                return ValidationResult<RoleDto>.WithErrors([AdministrationErrors.InvalidName]);
            if (db.ChangeTracker.HasChanges())
                return Result.Failure<RoleDto>(Error.Conflict);

            var role = new ApplicationRole { Name = name };
            try
            {
                var result = await roles.CreateAsync(role);
                return result.Succeeded ? Result.Success(new RoleDto(role.Id, name)) : Result.Failure<RoleDto>(Failure(result));
            }
            finally
            {
                db.Entry(role).State = EntityState.Detached;
            }
        }, Result.Failure<RoleDto>, token);

    public Task<Result> RenameRoleAsync(Guid roleId, string name, CancellationToken token) =>
        ExecuteAsync(guard, "rename", null, roleId, async () =>
        {
            if (ProtectedRoles.Reserved(name)) return Result.Failure(Error.Forbidden);
            if (!ValidNormalizedName(name))
                return ValidationResult.WithErrors([AdministrationErrors.InvalidName]);
            if (db.ChangeTracker.HasChanges())
                return Result.Failure(Error.Conflict);

            var role = await LoadAsync(roleId, deleting: false, token);
            if (role is null)
                return Result.Failure(AdministrationErrors.RoleMissing);

            try
            {
                role.Name = name;
                var result = await roles.UpdateAsync(role);
                return result.Succeeded ? Result.Success() : Result.Failure(Failure(result));
            }
            finally
            {
                db.Entry(role).State = EntityState.Detached;
            }
        }, Result.Failure, token);

    public Task<Result> DeleteRoleAsync(Guid roleId, CancellationToken token) =>
        ExecuteAsync(guard, "delete", null, roleId, async () =>
        {
            if (db.ChangeTracker.HasChanges())
                return Result.Failure(Error.Conflict);

            await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(token) : null;
            var role = await LoadAsync(roleId, deleting: true, token);
            if (role is null)
                return Result.Failure(AdministrationErrors.RoleMissing);

            try
            {
                // Check after obtaining the lock, in a fresh READ COMMITTED statement.
                if (await db.UserRoles.AnyAsync(m => m.RoleId == roleId, token) ||
                    await db.RoleClaims.AnyAsync(c => c.RoleId == roleId, token))
                    return Result.Failure(AdministrationErrors.RoleInUse);

                token.ThrowIfCancellationRequested();
                var result = await roles.DeleteAsync(role);
                if (!result.Succeeded)
                    return Result.Failure(Failure(result));
                if (transaction is not null) await transaction.CommitAsync(token);
                return Result.Success();
            }
            finally
            {
                db.Entry(role).State = EntityState.Detached;
            }
        }, Result.Failure, token);

    private Task<ApplicationRole?> LoadAsync(Guid id, bool deleting, CancellationToken token)
    {
        // Don't reuse an earlier snapshot of this role in a long-lived scope.
        if (db.Roles.Local.FindEntry(id) is { } entry)
            entry.State = EntityState.Detached;
        return deleting
            ? db.Roles.FromSql($"""SELECT * FROM "AspNetRoles" WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync(token)
            : db.Roles.SingleOrDefaultAsync(r => r.Id == id, token);
    }
}
