using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Persistence;
using Persistence.Email;
using Persistence.Identity;
using WebApi.Authentication;

namespace WebApi.Pages.Account;

public sealed class MfaModel(SessionAccess sessions, UserManager<ApplicationUser> users,
    ApplicationDbContext db, AccountCredentials credentials, SessionRevocationService revocations,
    SecurityMail mail, IDataProtectionProvider protection, IUserStore<ApplicationUser> store,
    IConfiguration configuration) : PageModel
{
    private sealed record Setup(Guid Id, string Stamp, string? Session, string Key)
    {
        public override string ToString() => nameof(Setup);
    }

    public string Operation => Request.Path.Value!.TrimEnd('/').Split('/')[^1].ToLowerInvariant();
    public bool Enabled { get; private set; }
    public bool Failed { get; private set; }
    public string? Key { get; private set; }
    public bool AwaitingCode { get; private set; }
    public string? Proof { get; private set; }
    public string[]? Codes { get; private set; }
    public int Remaining { get; private set; }
    private ITimeLimitedDataProtector Protector =>
        protection.CreateProtector("IdentityApi.Mfa.Setup.v2", Operation).ToTimeLimitedDataProtector();

    public async Task<IActionResult> OnGetAsync()
    {
        if (Operation == "recover") return Page();
        if (await sessions.CurrentAsync(User) is not { } user) return LocalRedirect("/account/login");
        Enabled = user.TwoFactorEnabled;
        if (Enabled) Remaining = await users.CountRecoveryCodesAsync(user);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromForm] string? password, [FromForm] string? code,
        [FromForm] string? proof, [FromForm] string? email, [FromForm] string? backup, CancellationToken ct)
    {
        Failed = true;
        if (Operation == "recover")
        {
            if (code != null) return await CompleteAsync(Request.Cookies[SessionAccess.Recovery], code, ct);
            return await RecoverAsync(email, password, backup, ct);
        }
        if (proof != null && Operation is "replace" or "mfa") return await CompleteAsync(proof, code, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await sessions.LockCurrentAsync(User, ct) is not { } user) return LocalRedirect("/account/login");
        Enabled = user.TwoFactorEnabled;
        if (Enabled == (Operation == "mfa")) return Page();
        if (!await credentials.VerifyAsync(user, password, code))
        {
            await tx.CommitAsync(ct);
            return Page();
        }
        switch (Operation)
        {
            case "replace":
            case "mfa":
                Key = users.GenerateNewAuthenticatorKey();
                if (!Enabled)
                {
                    await ((IUserAuthenticatorKeyStore<ApplicationUser>)store).SetAuthenticatorKeyAsync(user, Key, ct);
                    await db.SaveChangesAsync(ct);
                }
                Proof = Protector.Protect(JsonSerializer.Serialize(new Setup(user.Id, user.SecurityStamp!,
                    User.FindFirstValue(SessionAccess.Session), Key)), TimeSpan.FromMinutes(configuration.GetValue("OAuth:ReauthenticationMinutes", 5)));
                break;
            case "disable":
                if (await credentials.PrivilegedAsync(user.Id, ct) ||
                    !(await users.SetTwoFactorEnabledAsync(user, false)).Succeeded ||
                    !(await users.ResetAuthenticatorKeyAsync(user)).Succeeded) return Page();
                await ClearCodesAsync(user, ct);
                await InvalidateAsync(user, "mfa.disabled", ct);
                break;
            case "recovery-codes":
                Codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))?.ToArray();
                if (Codes is not { Length: 10 }) throw new InvalidOperationException("Code generation failed.");
                await InvalidateAsync(user, "mfa.codes", ct);
                break;
            default: return BadRequest();
        }
        await tx.CommitAsync(ct);
        Failed = false;
        if (Key == null) await SessionAccess.ClearAsync(HttpContext);
        return Operation == "disable" ? LocalRedirect("/account/login") : Page();
    }

    private async Task<IActionResult> RecoverAsync(string? email, string? password, string? backup, CancellationToken ct)
    {
        if (email is not { Length: > 0 and <= 256 } || password is not { Length: > 0 and <= 256 } ||
            backup is not { Length: > 0 and <= 64 }) return Page();
        var account = await users.FindByEmailAsync(email.Trim());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (account == null || await revocations.LockAsync(account.Id, ct) is not { TwoFactorEnabled: true } user ||
            !AccountEligibility.CanSignIn(user) || user.NormalizedEmail != users.NormalizeEmail(email.Trim()))
        {
            credentials.RejectPassword(password);
            return Page();
        }
        if (!await users.CheckPasswordAsync(user, password) ||
            !(await users.RedeemTwoFactorRecoveryCodeAsync(user, backup)).Succeeded)
        {
            await users.AccessFailedAsync(user);
            await tx.CommitAsync(ct);
            return Page();
        }
        await InvalidateAsync(user, "mfa.recovery.started", ct);
        var key = users.GenerateNewAuthenticatorKey();
        var lifetime = TimeSpan.FromMinutes(10);
        var ticket = Protector.Protect(JsonSerializer.Serialize(new Setup(user.Id, user.SecurityStamp!, null, key)), lifetime);
        await tx.CommitAsync(ct);
        await SessionAccess.ClearAsync(HttpContext);
        HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        Response.Cookies.Append(SessionAccess.Recovery, ticket, new CookieOptions
        {
            Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = lifetime
        });
        Key = key;
        Failed = false;
        return Page();
    }

    private async Task<IActionResult> CompleteAsync(string? proof, string? code, CancellationToken ct)
    {
        if (proof == null || code is not { Length: 6 } || !code.All(char.IsAsciiDigit)) return Page();
        Setup? setup;
        try { setup = JsonSerializer.Deserialize<Setup>(Protector.Unprotect(proof)); }
        catch (CryptographicException) { return Page(); }
        if (setup == null) return Page();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = Operation == "recover" ? await revocations.LockAsync(setup.Id, ct) : await sessions.LockCurrentAsync(User, ct);
        if (user == null || user.Id != setup.Id || !AccountEligibility.CanSignIn(user) ||
            user.SecurityStamp != setup.Stamp || user.TwoFactorEnabled == (Operation == "mfa") ||
            Operation != "recover" && setup.Session != User.FindFirstValue(SessionAccess.Session)) return Page();
        try { Protector.Unprotect(proof); } // recheck expiry after waiting
        catch (CryptographicException) { return Page(); }

        // Stage the replacement inside a savepoint. A failed proof must keep the previous seed.
        await tx.CreateSavepointAsync("before_seed", ct);
        if (Operation == "mfa")
        {
            if (await users.GetAuthenticatorKeyAsync(user) != setup.Key) return Page();
        }
        else
        {
            await ((IUserAuthenticatorKeyStore<ApplicationUser>)store).SetAuthenticatorKeyAsync(user, setup.Key, ct);
            await db.SaveChangesAsync(ct);
        }
        if (!await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code))
        {
            await tx.RollbackToSavepointAsync("before_seed", ct);
            db.ChangeTracker.Clear();
            var current = await revocations.LockAsync(setup.Id, ct);
            await users.AccessFailedAsync(current!);
            await tx.CommitAsync(ct);
            // A retry must prove possession of the new seed without disclosing it again.
            AwaitingCode = true;
            Proof = Operation == "recover" ? null : proof;
            return Page();
        }
        if (!(await users.SetTwoFactorEnabledAsync(user, true)).Succeeded) return Page();
        await ClearCodesAsync(user, ct);
        await InvalidateAsync(user, Operation == "mfa" ? "mfa.enabled" : "mfa.replaced", ct);
        await tx.CommitAsync(ct);
        await SessionAccess.ClearAsync(HttpContext);
        return LocalRedirect("/account/login");
    }

    private Task ClearCodesAsync(ApplicationUser user, CancellationToken ct) =>
        ((IUserTwoFactorRecoveryCodeStore<ApplicationUser>)store).ReplaceCodesAsync(user, [], ct);

    private async Task InvalidateAsync(ApplicationUser user, string action, CancellationToken ct)
    {
        await revocations.RevokeAllAsync(user, action, ct);
        mail.Notify(user.Id, user.Email!, action, EmailPurpose.MfaChanged);
        await db.SaveChangesAsync(ct);
    }
}
