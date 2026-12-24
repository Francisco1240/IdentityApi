using Domain.Shared;

namespace Application.Users.ActivateAccount;

public static class AccountActivationErrors
{
    public static readonly Error InvalidCode = new(
        "AccountActivation.InvalidLink",
        "The activation link is invalid or has expired.",
        ErrorType.Validation);

    public static readonly Error Compromised = new(
        "AccountActivation.PasswordCompromised",
        "Choose a password that is not common or compromised.",
        ErrorType.Validation);

    public static readonly Error Failed = new(
        "AccountActivation.Failed",
        "Account activation could not be completed.",
        ErrorType.Failure);

    public static ValidationResult InvalidLink() => ValidationResult.WithErrors([InvalidCode]);
}
