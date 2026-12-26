using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Administration;

public sealed record CreateRoleCommand(string? Name) : ICommand<RoleDto>;

internal sealed class CreateRoleCommandHandler(IRoleAdministration administration)
    : ICommandHandler<CreateRoleCommand, RoleDto>
{
    public async ValueTask<Result<RoleDto>> Handle(CreateRoleCommand request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Any(char.IsControl) || request.Name.Trim().Length > 256)
            return ValidationResult<RoleDto>.WithErrors([AdministrationErrors.InvalidName]);
        return await administration.CreateRoleAsync(request.Name.Trim(), cancellationToken);
    }
}
