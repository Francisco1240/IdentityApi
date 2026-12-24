using Application.Administration;
using Application.Shared;
using Domain.Shared;

namespace Application.Abstractions.Identity;

public interface IRoleAdministration
{
    Task<Result<PagedResult<RoleDto>>> GetRolesAsync(int page, int pageSize, CancellationToken token);
    Task<Result<RoleDto>> GetRoleByIdAsync(Guid roleId, CancellationToken token);
    Task<Result<RoleDto>> CreateRoleAsync(string name, CancellationToken token);
    Task<Result> RenameRoleAsync(Guid roleId, string name, CancellationToken token);
    Task<Result> DeleteRoleAsync(Guid roleId, CancellationToken token);
}
