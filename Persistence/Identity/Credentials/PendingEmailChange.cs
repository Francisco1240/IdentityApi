namespace Persistence.Identity;

internal sealed class PendingEmailChange
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid UserId { get; init; }
    public required string ProtectedEmail { get; init; }
    public required byte[] CredentialVersion { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public bool RequiresCurrentEmailConfirmation { get; init; }
    public DateTimeOffset? CurrentEmailConfirmedAtUtc { get; set; }
    public DateTimeOffset? NewEmailConfirmedAtUtc { get; set; }
}
