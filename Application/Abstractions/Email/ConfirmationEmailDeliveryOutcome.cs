namespace Application.Abstractions.Email;

public enum ConfirmationEmailDeliveryOutcome
{
    DeliveryUnknown,
    Accepted,
    Ineligible,
    ConnectionFailed,
    AuthenticationFailed,
    TransientFailure,
    PermanentFailure
}
