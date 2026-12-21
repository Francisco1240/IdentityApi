using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Persistence.Identity;

namespace WebApi.Pages.Account;

public sealed class LoginModel(SignInManager<ApplicationUser> signIn, UserManager<ApplicationUser> users,
    IPasswordHasher<ApplicationUser> hasher) : PageModel
{
    private static readonly ApplicationUser Dummy = new();
    private static readonly string DummyHash = new PasswordHasher<ApplicationUser>()
        .HashPassword(Dummy, Guid.NewGuid().ToString());
    public bool Failed { get; private set; }
    public bool SecondFactor { get; private set; }

    public async Task<IActionResult> OnPostAsync([FromForm] string? email, [FromForm] string? password,
        [FromForm] string? code, [FromQuery] string? returnUrl)
    {
        if (code is not null)
        {
            if (code.Length == 6 && (await signIn.TwoFactorAuthenticatorSignInAsync(code, false, false)).Succeeded)
                return Continue(returnUrl);
            SecondFactor = true;
        }
        else
        {
            var user = email is { Length: > 0 and <= 256 } && !email.Any(char.IsControl)
                ? await users.FindByEmailAsync(email.Trim()) : null;
            if (user is null || !user.EmailConfirmed || user.RegistrationExpiresAtUtc != null ||
                string.IsNullOrEmpty(user.PasswordHash) || await users.IsLockedOutAsync(user) ||
                password is not { Length: > 0 and <= 256 })
            {
                hasher.VerifyHashedPassword(Dummy, DummyHash, password ?? "");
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
        Url.IsLocalUrl(url) ? LocalRedirect(url!) : RedirectToPage("/Account/Mfa");
}
