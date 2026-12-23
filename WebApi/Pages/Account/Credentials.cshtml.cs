using Application.Abstractions.Identity;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Persistence;
using Persistence.Identity;
using WebApi.Authentication;
using WebApi.Email;

namespace WebApi.Pages.Account;

public sealed class CredentialsModel(ApplicationDbContext db, SessionAccess sessions, AccountCredentials credentials,
    IOptions<ReauthenticationOptions> reauthentication) : PageModel
{
    public string Operation => Request.Path.Value!.TrimEnd('/').Split('/')[^1].ToLowerInvariant();
    public bool Done { get; private set; }
    public bool Failed { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (Operation == "credentials") return NotFound();
        if (Operation is "change-email" or "change-password" && await sessions.CurrentAsync(User) == null)
            return LocalRedirect("/account/login");
        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromForm] string? email, [FromForm] string? password,
        [FromForm] string? next, [FromForm] string? factor, [FromForm] string? ticket, CancellationToken ct)
    {
        email = email?.Trim();
        var valid = email is { Length: > 0 and <= 256 } && EmailOptions.IsSingleMailbox(email);
        switch (Operation)
        {
            case "forgot-password":
                if (valid) await credentials.RequestResetAsync(email!, ct);
                Done = true;
                break;
            case "reset-password":
                Done = next != null && await credentials.ResetAsync(ticket, next, factor, ct);
                break;
            case "confirm-email-change":
                Done = await credentials.ConfirmEmailAsync(ticket, ct);
                break;
            case "change-email":
            case "change-password":
                ApplicationUser user;
                DateTimeOffset validUntil;
                await using (var tx = await db.Database.BeginTransactionAsync(ct))
                {
                    if (await sessions.LockCurrentAsync(User, ct) is not { } current) return LocalRedirect("/account/login");
                    user = current;
                    if (!await credentials.VerifyAsync(user, password, factor))
                    {
                        await tx.CommitAsync(ct);
                        Failed = true;
                        return Page();
                    }
                    validUntil = DateTimeOffset.UtcNow.Add(reauthentication.Value.Lifetime);
                    if (Operation == "change-password")
                    {
                        if (next == null || !await credentials.ChangePasswordAsync(user, password!, next, ct))
                        {
                            Failed = true;
                            return Page();
                        }
                        await tx.CommitAsync(ct);
                        await SessionAccess.ClearAsync(HttpContext);
                        return LocalRedirect("/account/login");
                    }
                    await tx.CommitAsync(ct);
                }
                // No password hashing under the producer lock. Revalidate the session and stamp there.
                Done = valid && !string.Equals(email, user.Email, StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParse(User.FindFirstValue(SessionAccess.Session), out var sid) &&
                    await credentials.RequestEmailAsync(user.Id, sid, user.SecurityStamp!, email!, validUntil, ct);
                break;
            default: return NotFound();
        }
        Failed = !Done;
        return Page();
    }
}
