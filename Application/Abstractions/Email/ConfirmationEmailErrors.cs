using Domain.Shared;

namespace Application.Abstractions.Email;

public static class ConfirmationEmailErrors
{
    public static readonly Error SchedulingUnavailable = new(
        "ConfirmationEmail.SchedulingUnavailable",
        "The request cannot be processed right now.",
        ErrorType.Failure);
}
