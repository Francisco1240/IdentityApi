using Domain.Shared;

namespace Application.Users.ConfirmEmail;

public static class EmailConfirmationErrors
{
    public static readonly Error InvalidCode = new(
        "EmailConfirmation.InvalidCode",
        "The confirmation link is invalid or has expired.",
        ErrorType.Validation);

    public static readonly Error Failed = new(
        "EmailConfirmation.Failed",
        "Email confirmation could not be completed.",
        ErrorType.Failure);

    public static ValidationResult InvalidLink() => ValidationResult.WithErrors([InvalidCode]);
}
