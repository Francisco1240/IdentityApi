using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Administration;

public sealed record GetRoleByIdQuery(Guid RoleId) : IQuery<RoleDto>;

internal sealed class GetRoleByIdQueryHandler(IRoleAdministration administration)
    : IQueryHandler<GetRoleByIdQuery, RoleDto>
{
    public async ValueTask<Result<RoleDto>> Handle(GetRoleByIdQuery request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.RoleId == Guid.Empty)
            return ValidationResult<RoleDto>.WithErrors([AdministrationErrors.InvalidId]);
        return await administration.GetRoleByIdAsync(request.RoleId, cancellationToken);
    }
}
