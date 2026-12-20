using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Application.Shared;
using Domain.Shared;

namespace Application.Administration;

public sealed record GetUsersByRoleQuery(Guid RoleId, int Page = 1, int PageSize = 20) : IQuery<PagedResult<UserSummary>>;

internal sealed class GetUsersByRoleQueryHandler(IUserAdministration administration)
    : IQueryHandler<GetUsersByRoleQuery, PagedResult<UserSummary>>
{
    public async ValueTask<Result<PagedResult<UserSummary>>> Handle(GetUsersByRoleQuery request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.RoleId == Guid.Empty)
            return ValidationResult<PagedResult<UserSummary>>.WithErrors([AdministrationErrors.InvalidId]);
        if (!Pagination.IsValid(request.Page, request.PageSize))
            return ValidationResult<PagedResult<UserSummary>>.WithErrors([AdministrationErrors.InvalidPage]);
        return await administration.GetUsersByRoleAsync(request.RoleId, request.Page, request.PageSize, cancellationToken);
    }
}
