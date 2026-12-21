using System.Security.Claims;
using Application.Administration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Persistence;
using Persistence.Identity;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace WebApi.Authentication;

public sealed class SessionAccess(ApplicationDbContext db, UserManager<ApplicationUser> users,
    IOpenIddictAuthorizationManager grants, IOpenIddictTokenManager tokens)
{
    internal const string Session = "identity_session", Started = "identity_started", Stamp = "identity_stamp";

    internal async Task<ApplicationUser?> CurrentAsync(ClaimsPrincipal principal)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null || user.SecurityStamp != principal.FindFirstValue(users.Options.ClaimsIdentity.SecurityStampClaimType)
            || !await EligibleAsync(user)) return null;
        return user;
    }

    internal async Task<bool> EligibleAsync(ApplicationUser user) =>
        user.EmailConfirmed && user.RegistrationExpiresAtUtc is null && !string.IsNullOrEmpty(user.PasswordHash)
        && !await users.IsLockedOutAsync(user);

    internal async Task<bool> CanAdministerAsync(ApplicationUser user, ClaimsPrincipal principal,
        bool fresh, CancellationToken token) =>
        user.TwoFactorEnabled && principal.HasClaim("amr", "mfa") &&
        long.TryParse(principal.FindFirstValue(Started), out var start) &&
        start <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() &&
        (!fresh || start > DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeSeconds()) &&
        await db.UserRoles.AnyAsync(r => r.UserId == user.Id &&
            (r.RoleId == ProtectedRoles.Root || r.RoleId == ProtectedRoles.Admin), token);

    internal async Task EndAsync(HttpContext context, CancellationToken token)
    {
        var principal = (await context.AuthenticateAsync(IdentityConstants.ApplicationScheme)).Principal;
        if (principal?.FindFirstValue(Session) is string session && users.GetUserId(principal) is string subject)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var active = new List<object>();
            await foreach (var item in grants.FindAsync(subject, null, Statuses.Valid, null, null, token)) active.Add(item);
            foreach (var grant in active)
            {
                var props = await grants.GetPropertiesAsync(grant, token);
                if (!props.TryGetValue(Session, out var value) || value.GetString() != session) continue;
                if (!await grants.TryRevokeAsync(grant, token)) throw new InvalidOperationException("Logout conflict.");
                await tokens.RevokeByAuthorizationIdAsync((await grants.GetIdAsync(grant, token))!, token);
            }
            await transaction.CommitAsync(token);
        }
        await context.SignOutAsync(IdentityConstants.ApplicationScheme);
        await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
    }

    internal async Task EndAllAsync(HttpContext context, CancellationToken token, bool enableMfa = false)
    {
        if (await CurrentAsync(context.User) is { } user)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var update = enableMfa ? await users.SetTwoFactorEnabledAsync(user, true)
                : await users.UpdateSecurityStampAsync(user);
            if (!update.Succeeded)
                throw new InvalidOperationException("Session invalidation conflict.");
            await grants.RevokeBySubjectAsync(user.Id.ToString(), token);
            await tokens.RevokeBySubjectAsync(user.Id.ToString(), token);
            db.Add(new SecurityAuditEvent { ActorId = user.Id, Action = enableMfa ? "mfa.enabled" : "logout.all", Client = "account" });
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        await context.SignOutAsync(IdentityConstants.ApplicationScheme);
        await context.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
    }
}
