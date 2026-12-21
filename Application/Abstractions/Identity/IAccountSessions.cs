using Domain.Shared;

namespace Application.Abstractions.Identity;

public sealed record AccountDetails(Guid Id, string Email, bool EmailConfirmed, bool MfaEnabled, bool HasPassword)
{
    public override string ToString() => nameof(AccountDetails);
}

public sealed record SessionSummary(Guid Id, DateTimeOffset AuthenticatedAtUtc, DateTimeOffset ExpiresAtUtc,
    string AuthenticationMethod);

public interface IAccountSessions
{
    Task<Result<AccountDetails>> CurrentAsync(CancellationToken ct);
    Task<Result<IReadOnlyList<SessionSummary>>> ListAsync(int page, CancellationToken ct);
    Task<Result> RevokeAsync(Guid? sessionId, CancellationToken ct);
}
