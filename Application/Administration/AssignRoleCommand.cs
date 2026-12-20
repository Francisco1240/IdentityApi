using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Administration;

public sealed record AssignRoleCommand(Guid UserId, Guid RoleId) : ICommand;

internal sealed class AssignRoleCommandHandler(IUserAdministration administration)
    : ICommandHandler<AssignRoleCommand>
{
    public async ValueTask<Result> Handle(AssignRoleCommand request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.UserId == Guid.Empty || request.RoleId == Guid.Empty)
            return ValidationResult.WithErrors([AdministrationErrors.InvalidId]);
        return await administration.AssignRoleAsync(request.UserId, request.RoleId, cancellationToken);
    }
}
