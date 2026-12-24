using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Administration;

public sealed record DeleteRoleCommand(Guid RoleId) : ICommand;

internal sealed class DeleteRoleCommandHandler(IRoleAdministration administration)
    : ICommandHandler<DeleteRoleCommand>
{
    public async ValueTask<Result> Handle(DeleteRoleCommand request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.RoleId == Guid.Empty)
            return ValidationResult.WithErrors([AdministrationErrors.InvalidId]);
        return await administration.DeleteRoleAsync(request.RoleId, cancellationToken);
    }
}
