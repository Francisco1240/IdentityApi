using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Application.Shared;
using Domain.Shared;

namespace Application.Administration;

public sealed record GetRolesQuery(int Page = 1, int PageSize = 20) : IQuery<PagedResult<RoleDto>>;

internal sealed class GetRolesQueryHandler(IRoleAdministration administration)
    : IQueryHandler<GetRolesQuery, PagedResult<RoleDto>>
{
    public async ValueTask<Result<PagedResult<RoleDto>>> Handle(GetRolesQuery request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Pagination.IsValid(request.Page, request.PageSize))
            return ValidationResult<PagedResult<RoleDto>>.WithErrors([AdministrationErrors.InvalidPage]);
        return await administration.GetRolesAsync(request.Page, request.PageSize, cancellationToken);
    }
}
