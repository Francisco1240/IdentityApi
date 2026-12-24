using Application.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Persistence;
using WebApi.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Persistence.Identity;

namespace WebApi.Pages.Account;

public sealed class LoginModel(SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users,
    AccountCredentials credentials, ApplicationDbContext db, SessionRevocationService sessions) : PageModel
{
    public bool Failed { get; private set; }
    public bool SecondFactor { get; private set; }

    public async Task<IActionResult> OnPostAsync([FromForm] string? email, [FromForm] string? password,
        [FromForm] string? code, [FromQuery] string? returnUrl)
    {
        var ct = HttpContext.RequestAborted;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var response = await AuthenticateAsync(email, password, code, returnUrl, ct);
        await tx.CommitAsync(ct);
        return response;
    }

    private async Task<IActionResult> AuthenticateAsync(string? email, string? password, string? code,
        string? returnUrl, CancellationToken ct)
    {
        if (code is not null)
        {
            var pending = (await HttpContext.AuthenticateAsync(IdentityConstants.TwoFactorUserIdScheme)).Principal;
            if (code.Length == 6 && Guid.TryParse(pending?.Identity?.Name, out var id) &&
                await sessions.LockAsync(id, ct) is { TwoFactorEnabled: true } account &&
                AccountEligibility.CanSignIn(account) && account.SecurityStamp == pending!.FindFirst(SessionAccess.Stamp)?.Value &&
                (await signIn.TwoFactorAuthenticatorSignInAsync(code, false, false)).Succeeded)
                return Continue(returnUrl);
            SecondFactor = true;
        }
        else
        {
            var user = email is { Length: > 0 and <= 256 } && !email.Any(char.IsControl)
                ? await users.FindByEmailAsync(email.Trim()) : null;
            if (user != null) user = await sessions.LockAsync(user.Id, ct);
            if (user is null || !AccountEligibility.CanSignIn(user) || user.NormalizedEmail != users.NormalizeEmail(email!.Trim()) ||
                password is not { Length: > 0 and <= PasswordPolicy.MaximumInputLength })
            {
                credentials.RejectPassword(password);
            }
            else
            {
                var result = await signIn.PasswordSignInAsync(user, password, false, lockoutOnFailure: true);
                if (result.Succeeded) return Continue(returnUrl);
                if (result.RequiresTwoFactor)
                {
                    SecondFactor = true;
                    return Page();
                }
            }
        }
        Failed = true;
        return Page();
    }

    private IActionResult Continue(string? url) =>
        Url.IsLocalUrl(url) ? LocalRedirect(url!) : LocalRedirect("/account");
}
