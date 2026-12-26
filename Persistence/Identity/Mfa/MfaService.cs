using System.Security.Claims;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Application.Users;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Persistence.Identity.Mfa;

internal sealed class MfaService(UserManager<ApplicationUser> users, ApplicationDbContext db,
    AccountCredentials credentials, SessionRevocationService sessions,
    IDataProtectionProvider protection, IUserStore<ApplicationUser> store,
    IOptions<ReauthenticationOptions> reauthentication) : IMfaService
{
    private const int CodeCount = 10;
    private static readonly MfaResult Failed = new(MfaOutcome.Failed);

    public async Task<(bool Enabled, int Remaining)?> StatusAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        if (await sessions.CurrentAsync(principal, ct: ct) is not { } user) return null;
        return (user.TwoFactorEnabled, user.TwoFactorEnabled ? await users.CountRecoveryCodesAsync(user) : 0);
    }

    public async Task<MfaResult> BeginAsync(ClaimsPrincipal principal, MfaOperation operation,
        string? password, string? code, CancellationToken ct)
    {
        if (operation is not (MfaOperation.Enroll or MfaOperation.Replace or MfaOperation.Disable or MfaOperation.GenerateCodes))
            return Failed;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await sessions.LockCurrentAsync(principal, ct) is not { } user) return new(MfaOutcome.LoginRequired);
        var rejected = new MfaResult(MfaOutcome.Failed) { Enabled = user.TwoFactorEnabled };
        if (user.TwoFactorEnabled == (operation == MfaOperation.Enroll)) return rejected;
        if (!await credentials.VerifyAsync(user, password, code))
        {
            await tx.CommitAsync(ct);
            return rejected;
        }

        MfaResult result;
        switch (operation)
        {
            case MfaOperation.Replace:
            case MfaOperation.Enroll:
                result = Challenge(user, operation, principal.FindFirstValue(SessionRevocationService.SessionClaim));
                if (!user.TwoFactorEnabled) await SetKeyAsync(user, result.Key!, ct);
                break;
            case MfaOperation.Disable:
                if (await credentials.PrivilegedAsync(user.Id, ct) ||
                    !(await users.SetTwoFactorEnabledAsync(user, false)).Succeeded ||
                    !(await users.ResetAuthenticatorKeyAsync(user)).Succeeded) return rejected;
                await ClearCodesAsync(user, ct);
                await InvalidateAsync(user, "mfa.disabled", ct);
                result = new(MfaOutcome.Completed);
                break;
            case MfaOperation.GenerateCodes:
                var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, CodeCount))?.ToArray();
                if (codes is not { Length: CodeCount }) throw new InvalidOperationException("Code generation failed.");
                await InvalidateAsync(user, "mfa.codes", ct);
                result = new(MfaOutcome.Completed) { Codes = codes };
                break;
            default: return rejected;
        }
        await tx.CommitAsync(ct);
        return result;
    }

    private MfaResult Challenge(ApplicationUser user, MfaOperation operation, string? session)
    {
        var setup = new MfaSetup(user.Id, user.SecurityStamp!, session, users.GenerateNewAuthenticatorKey());
        var lifetime = operation == MfaOperation.Recover ? IMfaService.RecoveryLifetime : reauthentication.Value.Lifetime;
        return new(MfaOutcome.Challenge) { Key = setup.Key, Proof = setup.Protect(protection, operation, lifetime) };
    }

    public async Task<MfaResult> RecoverAsync(string? email, string? password, string? backup, CancellationToken ct)
    {
        if (email is not { Length: > 0 and <= 256 } || password is not { Length: > 0 and <= PasswordPolicy.MaximumInputLength } ||
            backup is not { Length: > 0 and <= 64 }) return Failed;
        var account = await users.FindByEmailAsync(email.Trim());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (account == null || await sessions.LockAsync(account.Id, ct) is not { TwoFactorEnabled: true } user ||
            !AccountEligibility.CanSignIn(user) || user.NormalizedEmail != users.NormalizeEmail(email.Trim()))
        {
            credentials.RejectPassword(password);
            return Failed;
        }
        if (!await users.CheckPasswordAsync(user, password) ||
            !(await users.RedeemTwoFactorRecoveryCodeAsync(user, backup)).Succeeded)
        {
            await users.AccessFailedAsync(user);
            await tx.CommitAsync(ct);
            return Failed;
        }
        await InvalidateAsync(user, "mfa.recovery.started", ct);
        var result = Challenge(user, MfaOperation.Recover, null);
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<MfaResult> CompleteAsync(ClaimsPrincipal principal, MfaOperation operation,
        string? proof, string? code, CancellationToken ct)
    {
        if (operation is not (MfaOperation.Enroll or MfaOperation.Replace or MfaOperation.Recover) ||
            proof == null || code is not { Length: 6 } || !code.All(char.IsAsciiDigit) ||
            MfaSetup.Read(protection, operation, proof) is not { } setup) return Failed;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = operation == MfaOperation.Recover
            ? await sessions.LockAsync(setup.Id, ct)
            : await sessions.LockCurrentAsync(principal, ct);
        if (user == null || user.Id != setup.Id || !AccountEligibility.CanSignIn(user) ||
            user.SecurityStamp != setup.Stamp || user.TwoFactorEnabled == (operation == MfaOperation.Enroll) ||
            operation != MfaOperation.Recover && setup.Session != principal.FindFirstValue(SessionRevocationService.SessionClaim) ||
            MfaSetup.Read(protection, operation, proof) is null) return Failed; // Recheck expiry after waiting.

        // Stage replacement inside a savepoint. Failure keeps the previous seed and counts the failure.
        await tx.CreateSavepointAsync("before_seed", ct);
        if (operation == MfaOperation.Enroll)
        {
            if (await users.GetAuthenticatorKeyAsync(user) != setup.Key) return Failed;
        }
        else await SetKeyAsync(user, setup.Key, ct);

        if (!await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code))
        {
            await tx.RollbackToSavepointAsync("before_seed", ct);
            db.ChangeTracker.Clear();
            var current = await sessions.LockAsync(setup.Id, ct);
            await users.AccessFailedAsync(current!);
            await tx.CommitAsync(ct);
            return new(MfaOutcome.RetryCode);
        }
        if (!(await users.SetTwoFactorEnabledAsync(user, true)).Succeeded) return Failed;
        await ClearCodesAsync(user, ct);
        await InvalidateAsync(user, operation == MfaOperation.Enroll ? "mfa.enabled" : "mfa.replaced", ct);
        await tx.CommitAsync(ct);
        return new(MfaOutcome.Completed);
    }

    private async Task SetKeyAsync(ApplicationUser user, string key, CancellationToken ct)
    {
        await ((IUserAuthenticatorKeyStore<ApplicationUser>)store).SetAuthenticatorKeyAsync(user, key, ct);
        await db.SaveChangesAsync(ct);
    }

    private Task ClearCodesAsync(ApplicationUser user, CancellationToken ct) =>
        ((IUserTwoFactorRecoveryCodeStore<ApplicationUser>)store).ReplaceCodesAsync(user, [], ct);

    private Task InvalidateAsync(ApplicationUser user, string action, CancellationToken ct) =>
        credentials.ChangedAsync(user, action, EmailPurpose.MfaChanged, ct);
}
