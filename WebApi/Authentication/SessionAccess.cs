using System.Security.Claims;
using Application.Administration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Persistence;
using Persistence.Identity;

namespace WebApi.Authentication;

public sealed class SessionAccess(ApplicationDbContext db, SessionRevocationService revocations)
{
    internal const string Recovery = "__Host-IdentityApi.Recovery";
    internal const string Session = SessionRevocationService.SessionClaim, Started = "identity_started", Stamp = "identity_stamp";

    internal Task<ApplicationUser?> CurrentAsync(ClaimsPrincipal principal, bool forLogout = false) =>
        revocations.CurrentAsync(principal, forLogout);

    internal Task<ApplicationUser?> LockCurrentAsync(ClaimsPrincipal principal, CancellationToken ct, bool forLogout = false) =>
        revocations.LockCurrentAsync(principal, ct, forLogout);

    internal static bool HasMfa(ClaimsPrincipal principal, bool fresh, DateTimeOffset now) =>
        principal.HasClaim("amr", "mfa") &&
        long.TryParse(principal.FindFirstValue(Started), out var start) &&
        start <= now.ToUnixTimeSeconds() &&
        (!fresh || start > now.AddMinutes(-15).ToUnixTimeSeconds());

    internal async Task<bool> CanAdministerAsync(ApplicationUser user, ClaimsPrincipal principal,
        CancellationToken token) =>
        user.TwoFactorEnabled && HasMfa(principal, true, DateTimeOffset.UtcNow) &&
        await db.UserRoles.AnyAsync(r => r.UserId == user.Id &&
            (r.RoleId == ProtectedRoles.Root || r.RoleId == ProtectedRoles.Admin), token);

    internal Task EndAsync(HttpContext context, CancellationToken ct) => LogoutAsync(context, false, ct);
    internal Task EndAllAsync(HttpContext context, CancellationToken ct) => LogoutAsync(context, true, ct);

    private async Task LogoutAsync(HttpContext context, bool all, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await LockCurrentAsync(context.User, ct, forLogout: true) is { } user)
        {
            if (all)
                await revocations.LogoutAllAsync(user, ct);
            else if (Guid.TryParse(context.User.FindFirstValue(Session), out var sid))
                await revocations.RevokeAsync(user.Id, sid, ct);
            await tx.CommitAsync(ct);
        }
        await ClearAsync(context);
    }

    internal static async Task ClearAsync(HttpContext context)
    {
        await context.SignOutAsync(IdentityConstants.ApplicationScheme);
        await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
        context.Response.Cookies.Delete(Recovery, new CookieOptions { Secure = true, Path = "/" });
    }
}
