using System.Security.Claims;
using Application.Abstractions.Email;
using Persistence.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Persistence.Identity;

public sealed class SessionRevocationService(ApplicationDbContext db, UserManager<ApplicationUser> users,
    IOpenIddictAuthorizationManager grants, IOpenIddictTokenManager tokens, SecurityMail mail)
{
    public const string SessionClaim = "identity_session";

    public async Task<ApplicationUser?> CurrentAsync(ClaimsPrincipal principal, bool forLogout = false, CancellationToken ct = default)
    {
        if (principal.Identity?.IsAuthenticated != true || !Guid.TryParse(users.GetUserId(principal), out var id) ||
            !Guid.TryParse(principal.FindFirstValue(SessionClaim), out var sid)) return null;
        // Evaluate expiry after acquiring the row lock, not at transaction start.
        var now = DateTimeOffset.UtcNow;
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id &&
            db.Set<UserSession>().Any(s => s.Id == sid && s.UserId == id && s.RevokedAtUtc == null &&
                s.ExpiresAtUtc > now), ct);
        return user != null && !string.IsNullOrEmpty(user.SecurityStamp) &&
            (forLogout ? AccountEligibility.Active(user) : AccountEligibility.CanSignIn(user)) &&
            user.SecurityStamp == principal.FindFirstValue(users.Options.ClaimsIdentity.SecurityStampClaimType) ? user : null;
    }

    public async Task<ApplicationUser?> LockCurrentAsync(ClaimsPrincipal principal, CancellationToken ct, bool forLogout = false)
    {
        if (!Guid.TryParse(users.GetUserId(principal), out var id)) return null;
        var user = await LockAsync(id, ct);
        return await CurrentAsync(principal, forLogout, ct) is null ? null : user;
    }

    // All credential writes and authorization decisions acquire the user row first.
    public async Task<ApplicationUser?> LockAsync(Guid id, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Account transaction required.");
        if (db.Users.Local.FindEntry(id) is { } cached) cached.State = EntityState.Detached;
        return await db.Users.FromSql($"""SELECT * FROM "AspNetUsers" WHERE "Id" = {id} FOR UPDATE""")
            .SingleOrDefaultAsync(ct);
    }

    // Bypass tracked OpenIddict entities loaded before waiting for the account lock.
    public async Task<bool> ValidTokenAsync(Guid userId, string? grantId, string? tokenId, CancellationToken ct) =>
        Guid.TryParse(grantId, out var grant) && Guid.TryParse(tokenId, out var token) &&
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT FROM "OpenIddictAuthorizations" a
                JOIN "OpenIddictTokens" t ON t."AuthorizationId" = a."Id"
                WHERE a."Id" = {grant} AND a."Subject" = {userId.ToString()} AND a."Status" = 'valid'
                  AND t."Id" = {token} AND t."Subject" = a."Subject" AND t."Status" = 'valid'
                  AND t."ExpirationDate" > statement_timestamp()) AS "Value"
            """).SingleAsync(ct);

    public async Task LogoutAllAsync(ApplicationUser user, CancellationToken ct)
    {
        await RevokeAllAsync(user, "logout.all", ct);
        mail.Notify(user.Id, user.Email!, "logout.all", EmailPurpose.SessionsRevoked);
        await db.SaveChangesAsync(ct);
    }

    public async Task RevokeAllAsync(ApplicationUser user, string reason, CancellationToken ct, bool rotate = true)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Account transaction required.");
        if (rotate && !(await users.UpdateSecurityStampAsync(user)).Succeeded)
            throw new InvalidOperationException("Credential conflict.");
        await db.Set<UserSession>().Where(s => s.UserId == user.Id && s.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAtUtc, DateTimeOffset.UtcNow)
                .SetProperty(x => x.RevocationReason, reason), ct);
        await mail.CancelChallengesAsync(user.Id, includePasswordReset: true, ct);
        await grants.RevokeBySubjectAsync(user.Id.ToString(), ct);
        await tokens.RevokeBySubjectAsync(user.Id.ToString(), ct);
    }

    public async Task PruneAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        await db.Set<PendingEmailChange>().Where(p => p.ExpiresAtUtc <= DateTimeOffset.UtcNow).ExecuteDeleteAsync(ct);
        // Retain expired interactive sessions beyond the maximum offline lifetime.
        await db.Set<UserSession>().Where(s => s.ExpiresAtUtc < cutoff).ExecuteDeleteAsync(ct);
    }

    public async Task RevokeAsync(Guid userId, Guid sessionId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Account transaction required.");
        var count = await db.Set<UserSession>().Where(s => s.UserId == userId && s.Id == sessionId && s.RevokedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAtUtc, DateTimeOffset.UtcNow)
                .SetProperty(x => x.RevocationReason, "logout"), ct);
        if (count == 0) return;
        var active = new List<object>();
        await foreach (var item in grants.FindAsync(userId.ToString(), null, Statuses.Valid, null, null, ct))
            active.Add(item);
        foreach (var grant in active)
        {
            var props = await grants.GetPropertiesAsync(grant, ct);
            if (!props.TryGetValue(SessionClaim, out var value) || value.GetString() != sessionId.ToString("N")) continue;
            if (!await grants.TryRevokeAsync(grant, ct)) throw new InvalidOperationException("Logout conflict.");
            await tokens.RevokeByAuthorizationIdAsync((await grants.GetIdAsync(grant, ct))!, ct);
        }
        db.Add(new SecurityAuditEvent { ActorId = userId, UserId = userId, Action = "session.revoked", Client = "account" });
        await db.SaveChangesAsync(ct);
    }
}
