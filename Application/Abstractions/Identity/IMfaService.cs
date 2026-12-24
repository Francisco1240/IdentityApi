using System.Security.Claims;

namespace Application.Abstractions.Identity;

public enum MfaOperation { Enroll, Replace, Disable, GenerateCodes, Recover }
public enum MfaOutcome { Failed, LoginRequired, Challenge, RetryCode, Completed }

// Keep keys, proofs and recovery codes out of generated record formatting.
public sealed class MfaResult(MfaOutcome outcome)
{
    public MfaOutcome Outcome { get; } = outcome;
    public bool Enabled { get; init; }
    public string? Key { get; init; }
    public string? Proof { get; init; }
    public string[]? Codes { get; init; }
}

public interface IMfaService
{
    static TimeSpan RecoveryLifetime => TimeSpan.FromMinutes(10);

    Task<(bool Enabled, int Remaining)?> StatusAsync(ClaimsPrincipal principal, CancellationToken ct);
    Task<MfaResult> BeginAsync(ClaimsPrincipal principal, MfaOperation operation, string? password, string? code, CancellationToken ct);
    Task<MfaResult> RecoverAsync(string? email, string? password, string? backup, CancellationToken ct);
    Task<MfaResult> CompleteAsync(ClaimsPrincipal principal, MfaOperation operation, string? proof, string? code, CancellationToken ct);
}
