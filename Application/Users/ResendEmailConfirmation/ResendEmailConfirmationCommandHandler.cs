using Application.Abstractions.Email;
using Application.Abstractions.Messaging;
using Application.Users.RegisterUser;
using Domain.Shared;
using EmailAddressAttribute = System.ComponentModel.DataAnnotations.EmailAddressAttribute;

namespace Application.Users.ResendEmailConfirmation;

public sealed class ResendEmailConfirmationCommandHandler(IConfirmationEmailScheduler scheduler)
    : ICommandHandler<ResendEmailConfirmationCommand>
{
    private static readonly EmailAddressAttribute EmailFormat = new();

    public async ValueTask<Result> Handle(ResendEmailConfirmationCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var email = command.Email?.Trim();
        if (string.IsNullOrEmpty(email))
        {
            return ValidationResult.WithErrors([RegistrationErrors.EmailRequired]);
        }

        if (email.Length > 256)
        {
            return ValidationResult.WithErrors([RegistrationErrors.EmailTooLong]);
        }

        if (!EmailFormat.IsValid(email))
        {
            return ValidationResult.WithErrors([RegistrationErrors.InvalidEmail]);
        }

        return await scheduler.ScheduleResendAsync(email, cancellationToken);
    }
}
