using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Domain.Shared;

namespace Application.Users.RegisterUser;

public sealed class RegisterUserCommandHandler(IUserRegistrationService registration)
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
        return await registration.RegisterAsync(email!, command.Password!, cancellationToken);
    }
}
