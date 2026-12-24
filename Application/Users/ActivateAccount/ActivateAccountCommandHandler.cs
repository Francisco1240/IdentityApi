using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Users.ActivateAccount;

public sealed class ActivateAccountCommandHandler(IAccountActivationService activation)
    : ICommandHandler<ActivateAccountCommand>
{
    public async ValueTask<Result> Handle(ActivateAccountCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (command.UserId == Guid.Empty || string.IsNullOrWhiteSpace(command.Code))
        {
            return AccountActivationErrors.InvalidLink();
        }

        return await activation.ActivateAsync(command.UserId, command.Code, command.Password, cancellationToken);
    }
}
