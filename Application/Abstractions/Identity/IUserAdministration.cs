using Application.Administration;
using Application.Shared;
using Domain.Shared;

namespace Application.Abstractions.Identity;

public interface IUserAdministration
{
    Task<Result<PagedResult<UserSummary>>> GetUsersAsync(int page, int pageSize, CancellationToken token);
    Task<Result<UserDetails>> GetUserByIdAsync(Guid userId, CancellationToken token);
    Task<Result<PagedResult<UserSummary>>> GetUsersByRoleAsync(Guid roleId, int page, int pageSize, CancellationToken token);
    Task<Result> ManageAccountAsync(Guid userId, AccountOperation operation, CancellationToken token);
    Task<Result> AssignRoleAsync(Guid userId, Guid roleId, CancellationToken token);
    Task<Result> RevokeRoleAsync(Guid userId, Guid roleId, CancellationToken token);
}
