using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Administration;

public sealed record RevokeRoleCommand(Guid UserId, Guid RoleId) : ICommand;

internal sealed class RevokeRoleCommandHandler(IUserAdministration administration)
    : ICommandHandler<RevokeRoleCommand>
{
    public async ValueTask<Result> Handle(RevokeRoleCommand request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.UserId == Guid.Empty || request.RoleId == Guid.Empty)
            return ValidationResult.WithErrors([AdministrationErrors.InvalidId]);
        return await administration.RevokeRoleAsync(request.UserId, request.RoleId, cancellationToken);
    }
}
