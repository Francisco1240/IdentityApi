using System.Diagnostics;

namespace Persistence.Identity;

public sealed class SecurityAuditEvent
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset OccurredAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public required string Action { get; init; }
    public Guid? ActorId { get; init; }
    public required string Client { get; init; }
    public Guid? UserId { get; init; }
    public Guid? RoleId { get; init; }
    public Application.Abstractions.Email.EmailPurpose? PendingNotification { get; set; }
    public string? ProtectedRecipient { get; set; }
    public string? TraceId { get; init; } = Activity.Current?.TraceId.ToString();
}
