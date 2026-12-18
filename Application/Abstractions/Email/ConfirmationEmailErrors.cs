using Domain.Shared;

namespace Application.Abstractions.Email;

public static class ConfirmationEmailErrors
{
    public static readonly Error SchedulingUnavailable = new(
        "ConfirmationEmail.SchedulingUnavailable",
        "The request cannot be processed right now.",
        ErrorType.Failure);

    public static readonly Error DeliveryFailed = new(
        "ConfirmationEmail.DeliveryFailed",
        "The confirmation email could not be sent.",
        ErrorType.Failure);
}
