using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Administration;

public sealed record RenameRoleCommand(Guid RoleId, string? Name) : ICommand;

internal sealed class RenameRoleCommandHandler(IRoleAdministration administration)
    : ICommandHandler<RenameRoleCommand>
{
    public async ValueTask<Result> Handle(RenameRoleCommand request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.RoleId == Guid.Empty)
            return ValidationResult.WithErrors([AdministrationErrors.InvalidId]);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Any(char.IsControl) || request.Name.Trim().Length > 256)
            return ValidationResult.WithErrors([AdministrationErrors.InvalidName]);
        return await administration.RenameRoleAsync(request.RoleId, request.Name.Trim(), cancellationToken);
    }
}
