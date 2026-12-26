using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Application.Shared;
using Domain.Shared;

namespace Application.Administration;

public sealed record GetUsersQuery(int Page = 1, int PageSize = 20) : IQuery<PagedResult<UserSummary>>;

internal sealed class GetUsersQueryHandler(IUserAdministration administration)
    : IQueryHandler<GetUsersQuery, PagedResult<UserSummary>>
{
    public async ValueTask<Result<PagedResult<UserSummary>>> Handle(GetUsersQuery request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Pagination.IsValid(request.Page, request.PageSize))
            return ValidationResult<PagedResult<UserSummary>>.WithErrors([AdministrationErrors.InvalidPage]);
        return await administration.GetUsersAsync(request.Page, request.PageSize, cancellationToken);
    }
}
