using System.Diagnostics;
using Application.Abstractions.Email;
using Application.Abstractions.Messaging;
using Application.Users.RegisterUser;
using Domain.Shared;
using EmailAddressAttribute = System.ComponentModel.DataAnnotations.EmailAddressAttribute;

namespace Application.Users.ResendEmailConfirmation;

public sealed class ResendEmailConfirmationCommandHandler(IConfirmationEmailDelivery delivery)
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

        bool deliveryFailed;
        try
        {
            var result = await delivery.ResendAsync(email, cancellationToken);
            deliveryFailed = result.IsFailure;
        }
        catch (Exception)
        {
            // Never expose provider diagnostics or distinguish accounts through delivery errors.
            deliveryFailed = true;
        }

        if (deliveryFailed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Activity.Current?.SetTag("resend_email_confirmation.delivery_failed", true);
        }

        return Result.Success();
    }
}
