using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Administration;

public enum AccountOperation { Suspend, Reactivate, Unlock, RevokeSessions }

public sealed record ManageAccountCommand(Guid UserId, AccountOperation Operation) : ICommand;

internal sealed class ManageAccountCommandHandler(IUserAdministration users) : ICommandHandler<ManageAccountCommand>
{
    public async ValueTask<Result> Handle(ManageAccountCommand request, CancellationToken ct)
    {
        if (request.UserId == Guid.Empty || !Enum.IsDefined(request.Operation))
            return ValidationResult.WithErrors([AdministrationErrors.InvalidId]);
        return await users.ManageAccountAsync(request.UserId, request.Operation, ct);
    }
}
