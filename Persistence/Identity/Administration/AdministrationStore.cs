using Application.Administration;
using Application.Shared;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Persistence.Identity.Administration;

internal static class AdministrationStore
{
    internal static async Task<PagedResult<T>> PageAsync<T>(this IQueryable<T> ordered,
        int page, int size, CancellationToken token)
    {
        var total = await ordered.LongCountAsync(token);
        var items = await ordered.Skip(checked((page - 1) * size)).Take(size).ToListAsync(token);
        return new(items, page, size, total);
    }

    internal static Error Failure(IdentityResult result) => result.Errors.FirstOrDefault()?.Code switch
    {
        "DuplicateRoleName" => AdministrationErrors.DuplicateName,
        "ConcurrencyFailure" or "UserAlreadyInRole" or "UserNotInRole" => Error.Conflict,
        _ => AdministrationErrors.Failed
    };

    // Do not replay writes on an ambiguous commit. Only expose stable application errors.
    internal static async Task<T> ExecuteAsync<T>(AdministrationGuard guard, AdminOperation operation, Guid? user, Guid? role,
        Func<AdministrationState, Task<T>> execute, Func<Error, T> failure,
        CancellationToken token) where T : Result
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return await guard.RunAsync(operation, user, role, execute, failure, token);
        }
        catch (Exception ex) when (ex is DbUpdateException or NpgsqlException || PostgreSqlErrors.IsUnavailable(ex))
        {
            token.ThrowIfCancellationRequested();
            return failure(ex.GetBaseException() switch
            {
                PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "RoleNameIndex" }
                    => AdministrationErrors.DuplicateName,
                PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_AspNetUserRoles" }
                    => Error.Conflict,
                _ when PostgreSqlErrors.IsUnavailable(ex) => AdministrationErrors.Unavailable,
                _ => AdministrationErrors.Failed
            });
        }
    }
}
