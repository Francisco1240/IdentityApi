using System.Security.Claims;
using Application.Administration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Persistence;
using Persistence.Identity;

namespace WebApi.Authentication;

public sealed class SessionAccess(ApplicationDbContext db, UserManager<ApplicationUser> users,
    SessionRevocationService revocations)
{
    internal const string Recovery = "__Host-IdentityApi.Recovery";
    internal const string Session = SessionRevocationService.SessionClaim, Started = "identity_started", Stamp = "identity_stamp";

    internal async Task<ApplicationUser?> CurrentAsync(ClaimsPrincipal principal)
    {
        if (!Guid.TryParse(users.GetUserId(principal), out var id) ||
            !Guid.TryParse(principal.FindFirstValue(Session), out var sid)) return null;
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id &&
            db.Set<UserSession>().Any(s => s.Id == sid && s.UserId == id && s.RevokedAtUtc == null &&
                s.ExpiresAtUtc > DateTimeOffset.UtcNow));
        return user != null && AccountEligibility.CanSignIn(user) &&
            user.SecurityStamp == principal.FindFirstValue(users.Options.ClaimsIdentity.SecurityStampClaimType) ? user : null;
    }

    internal async Task<ApplicationUser?> LockCurrentAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!Guid.TryParse(users.GetUserId(principal), out var id)) return null;
        var user = await revocations.LockAsync(id, ct);
        return await CurrentAsync(principal) is null ? null : user;
    }

    internal async Task<bool> CanAdministerAsync(ApplicationUser user, ClaimsPrincipal principal,
        bool fresh, CancellationToken token) =>
        user.TwoFactorEnabled && principal.HasClaim("amr", "mfa") &&
        long.TryParse(principal.FindFirstValue(Started), out var start) &&
        start <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() &&
        (!fresh || start > DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeSeconds()) &&
        await db.UserRoles.AnyAsync(r => r.UserId == user.Id &&
            (r.RoleId == ProtectedRoles.Root || r.RoleId == ProtectedRoles.Admin), token);

    internal Task EndAsync(HttpContext context, CancellationToken ct) => LogoutAsync(context, false, ct);
    internal Task EndAllAsync(HttpContext context, CancellationToken ct) => LogoutAsync(context, true, ct);

    private async Task LogoutAsync(HttpContext context, bool all, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await LockCurrentAsync(context.User, ct) is { } user)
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
