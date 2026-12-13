using Domain.Shared;

namespace Application.Users.RegisterUser;

public static class RegistrationErrors
{
    public static readonly Error EmailRequired = new(
        "Registration.EmailRequired",
        "Email is required.",
        ErrorType.Validation);

    public static readonly Error EmailTooLong = new(
        "Registration.EmailTooLong",
        "Email must not exceed 256 characters.",
        ErrorType.Validation);

    public static readonly Error InvalidEmail = new(
        "Registration.InvalidEmail",
        "Email is invalid.",
        ErrorType.Validation);

    public static readonly Error PasswordRequired = new(
        "Registration.PasswordRequired",
        "Password is required.",
        ErrorType.Validation);

    public static readonly Error PasswordTooShort = new(
        "Registration.PasswordTooShort",
        "Password does not meet the minimum length.",
        ErrorType.Validation);

    public static readonly Error PasswordTooLong = new(
        "Registration.PasswordTooLong",
        "Password exceeds the maximum length.",
        ErrorType.Validation);

    public static readonly Error AccountAlreadyExists = new(
        "Registration.AccountAlreadyExists",
        "An account with this identifier already exists.",
        ErrorType.Conflict);

    public static readonly Error Failed = new(
        "Registration.Failed",
        "Registration could not be completed.",
        ErrorType.Failure);

}
