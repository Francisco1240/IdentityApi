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
        var errors = new List<Error>();

        if (string.IsNullOrEmpty(email))
        {
            errors.Add(RegistrationErrors.EmailRequired);
        }
        else if (email.Length > 256)
        {
            errors.Add(RegistrationErrors.EmailTooLong);
        }

        if (string.IsNullOrEmpty(command.Password))
        {
            errors.Add(RegistrationErrors.PasswordRequired);
        }

        if (errors.Count > 0)
        {
            return ValidationResult<RegisterUserResponse>.WithErrors(errors.ToArray());
        }

        // Password policy and email validity are evaluated by Identity, not duplicated here.
        var result = await registration.RegisterAsync(email!, command.Password!, cancellationToken);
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
