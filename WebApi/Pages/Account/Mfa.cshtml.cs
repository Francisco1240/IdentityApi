using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Persistence.Identity;
using WebApi.Authentication;
using System.Security.Cryptography;

namespace WebApi.Pages.Account;

public sealed class MfaModel(SessionAccess sessions, UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn, IDataProtectionProvider protection) : PageModel
{
    public bool Enabled { get; private set; }
    public bool Failed { get; private set; }
    public string? Key { get; private set; }
    public string? Proof { get; private set; }

    private async Task<ApplicationUser?> CurrentAsync()
    {
        var principal = (await HttpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme)).Principal;
        return principal is null ? null : await sessions.CurrentAsync(principal);
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (await CurrentAsync() is not { } user) return RedirectToPage("/Account/Login");
        Enabled = user.TwoFactorEnabled;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromForm] string? password, [FromForm] string? code,
        [FromForm] string? proof)
    {
        if (await CurrentAsync() is not { TwoFactorEnabled: false } user) return RedirectToPage("/Account/Login");
        var protector = protection.CreateProtector("IdentityApi.Mfa.Setup.v1", user.Id.ToString()).ToTimeLimitedDataProtector();
        Failed = true;
        if (!string.IsNullOrEmpty(password) && (await signIn.CheckPasswordSignInAsync(user, password, true)).Succeeded)
        {
            if (!(await users.ResetAuthenticatorKeyAsync(user)).Succeeded) return Page();
            await signIn.SignInAsync(user, false);
            Key = await users.GetAuthenticatorKeyAsync(user);
            Proof = protector.Protect(user.SecurityStamp!, TimeSpan.FromMinutes(5));
            Failed = false;
        }
        else if (proof != null && code is { Length: 6 })
        {
            try
            {
                if (protector.Unprotect(proof) != user.SecurityStamp) return Page();
            }
            catch (CryptographicException) { return Page(); }
            if (!await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code))
            {
                await users.AccessFailedAsync(user);
                return Page();
            }
            await sessions.EndAllAsync(HttpContext, HttpContext.RequestAborted, enableMfa: true);
            return RedirectToPage("/Account/Login");
        }
        return Page();
    }
}
