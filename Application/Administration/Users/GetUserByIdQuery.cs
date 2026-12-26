using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Administration;

public sealed record GetUserByIdQuery(Guid UserId) : IQuery<UserDetails>;

internal sealed class GetUserByIdQueryHandler(IUserAdministration administration)
    : IQueryHandler<GetUserByIdQuery, UserDetails>
{
    public async ValueTask<Result<UserDetails>> Handle(GetUserByIdQuery request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.UserId == Guid.Empty)
            return ValidationResult<UserDetails>.WithErrors([AdministrationErrors.InvalidId]);
        return await administration.GetUserByIdAsync(request.UserId, cancellationToken);
    }
}
