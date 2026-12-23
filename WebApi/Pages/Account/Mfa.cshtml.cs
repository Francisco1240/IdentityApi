using System.Security.Claims;
using Application.Abstractions.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WebApi.Authentication;

namespace WebApi.Pages.Account;

public sealed class MfaModel(IMfaService mfa) : PageModel
{
    public string Operation => Request.Path.Value!.TrimEnd('/').Split('/')[^1].ToLowerInvariant();
    public bool Enabled { get; private set; }
    public bool Failed { get; private set; }
    public string? Key { get; private set; }
    public bool AwaitingCode { get; private set; }
    public string? Proof { get; private set; }
    public string[]? Codes { get; private set; }
    public int Remaining { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (Operation == "recover") return Page();
        if (await mfa.StatusAsync(User, ct) is not { } status) return LocalRedirect("/account/login");
        (Enabled, Remaining) = status;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromForm] string? password, [FromForm] string? code,
        [FromForm] string? proof, [FromForm] string? email, [FromForm] string? backup, CancellationToken ct)
    {
        MfaOperation? operation = Operation switch
        {
            "mfa" => MfaOperation.Enroll,
            "replace" => MfaOperation.Replace,
            "disable" => MfaOperation.Disable,
            "recovery-codes" => MfaOperation.GenerateCodes,
            "recover" => MfaOperation.Recover,
            _ => null
        };
        if (operation is null) return BadRequest();
        var recovery = operation == MfaOperation.Recover;
        MfaResult result;
        if (recovery)
            result = code == null ? await mfa.RecoverAsync(email, password, backup, ct)
                : await mfa.CompleteAsync(User, operation.Value, Request.Cookies[SessionAccess.Recovery], code, ct);
        else if (proof != null && operation is MfaOperation.Replace or MfaOperation.Enroll)
            result = await mfa.CompleteAsync(User, operation.Value, proof, code, ct);
        else
            result = await mfa.BeginAsync(User, operation.Value, password, code, ct);

        Enabled = result.Enabled;
        switch (result.Outcome)
        {
            case MfaOutcome.LoginRequired:
                return LocalRedirect("/account/login");
            case MfaOutcome.Completed:
                await SessionAccess.ClearAsync(HttpContext);
                Codes = result.Codes;
                return Codes == null ? LocalRedirect("/account/login") : Page();
            case MfaOutcome.Challenge:
                Key = result.Key;
                if (recovery) await SetRecoveryCookieAsync(result.Proof!);
                else Proof = result.Proof;
                return Page();
            default:
                Failed = true;
                AwaitingCode = result.Outcome == MfaOutcome.RetryCode;
                if (AwaitingCode && !recovery) Proof = proof;
                return Page();
        }
    }

    private async Task SetRecoveryCookieAsync(string ticket)
    {
        await SessionAccess.ClearAsync(HttpContext);
        HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        Response.Cookies.Append(SessionAccess.Recovery, ticket, new CookieOptions
        {
            Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = IMfaService.RecoveryLifetime
        });
    }
}
