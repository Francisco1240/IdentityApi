namespace Persistence.Email;

internal enum ConfirmationEmailJobStatus : short
{
    Pending = 0,
    Processing = 1,
    Sent = 2,
    Failed = 3,
    Cancelled = 4
}

internal sealed class ConfirmationEmailJob
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid UserId { get; init; }
    public Application.Abstractions.Email.EmailPurpose Purpose { get; init; }
    public Guid? RelatedRequestId { get; init; }
    public string? ProtectedRecipient { get; init; }
    public byte[]? CredentialVersion { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public short AttemptCount { get; set; }
    public required DateTimeOffset NextAttemptAtUtc { get; set; }
    public ConfirmationEmailJobStatus Status { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public Guid? LockId { get; set; }
    public DateTimeOffset? LockedUntilUtc { get; set; }
    public string? FailureCode { get; set; }
}
