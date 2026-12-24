namespace Application.Abstractions.Email;

public enum EmailPurpose : short
{
    Activation = 0, PasswordRecovery = 1, ConfirmEmailChange = 2, ApproveEmailChange = 3,
    PasswordChanged = 4, EmailChanged = 5, MfaChanged = 6, AccountSuspended = 7,
    AccountReactivated = 8, SessionsRevoked = 9, EmailChangeRequested = 10
}
