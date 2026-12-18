using System.Diagnostics;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Users.RegisterUser;

public sealed class RegisterUserCommandHandler(
    IUserRegistrationService registration,
    IConfirmationEmailDelivery delivery)
    : ICommandHandler<RegisterUserCommand, RegisterUserResponse>
{
    public async ValueTask<Result<RegisterUserResponse>> Handle(
        RegisterUserCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var email = command.Email?.Trim();
        if (string.IsNullOrEmpty(email))
            return ValidationResult<RegisterUserResponse>.WithErrors([RegistrationErrors.EmailRequired]);
        if (email.Length > 256)
            return ValidationResult<RegisterUserResponse>.WithErrors([RegistrationErrors.EmailTooLong]);

        var result = await registration.RegisterAsync(email, cancellationToken);
        if (result.IsFailure)
        {
            return result;
        }

        await SendConfirmationAsync(result.Value.UserId);
        return result;
    }

    private async Task SendConfirmationAsync(Guid userId)
    {
        try
        {
            // The account is committed. Delivery owns its timeout even if the caller disconnects.
            var result = await delivery.SendByIdAsync(userId, CancellationToken.None);
            if (result.IsSuccess)
            {
                return;
            }
        }
        catch (Exception)
        {
            // Never expose delivery exceptions or turn a committed registration into a failure.
        }

        Activity.Current?.SetTag("registration.confirmation_delivery_failed", true);
    }
}
