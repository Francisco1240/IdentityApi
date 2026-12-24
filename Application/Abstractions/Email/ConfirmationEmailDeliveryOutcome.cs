namespace Application.Abstractions.Email;

public enum ConfirmationEmailDeliveryOutcome
{
    DeliveryUnknown = 0,
    Accepted = 1,
    Ineligible = 2,
    ConnectionFailed = 3,
    AuthenticationFailed = 4,
    TransientFailure = 5,
    PermanentFailure = 6,
    Deferred = 7
}
