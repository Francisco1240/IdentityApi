using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Users.ConfirmEmail;

public sealed class ConfirmEmailCommandHandler(IEmailConfirmationService confirmation)
    : ICommandHandler<ConfirmEmailCommand>
{
    public async ValueTask<Result> Handle(ConfirmEmailCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (command.UserId == Guid.Empty || string.IsNullOrWhiteSpace(command.Code))
        {
            return EmailConfirmationErrors.InvalidLink();
        }

        return await confirmation.ConfirmAsync(command.UserId, command.Code, cancellationToken);
    }
}
