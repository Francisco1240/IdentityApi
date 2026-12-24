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
        if (string.IsNullOrEmpty(email))
            return ValidationResult<RegisterUserResponse>.WithErrors([RegistrationErrors.EmailRequired]);
        if (email.Length > 256)
            return ValidationResult<RegisterUserResponse>.WithErrors([RegistrationErrors.EmailTooLong]);

        return await registration.RegisterAsync(email, cancellationToken);
    }
}
