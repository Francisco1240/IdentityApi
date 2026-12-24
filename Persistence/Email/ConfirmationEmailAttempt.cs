using Application.Abstractions.Email;

namespace Persistence.Email;

internal sealed class ConfirmationEmailAttempt
{
    // The reservation's LockId identifies the attempt. JobId is historical, not a foreign key.
    public EmailPurpose Purpose { get; init; }
    public required Guid Id { get; init; }
    public required Guid JobId { get; init; }
    public required byte[] RecipientKey { get; init; }
    public required DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public ConfirmationEmailDeliveryOutcome? Outcome { get; set; }
}
