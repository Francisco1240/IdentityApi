using Application.Abstractions.Identity;
using Domain.Shared;
using Microsoft.EntityFrameworkCore;

namespace Persistence.Identity;

internal sealed class AccountSessions(ApplicationDbContext db, SessionRevocationService sessions,
    ICurrentActor? actor = null) : IAccountSessions
{
    private async Task<ApplicationUser?> CurrentUserAsync(CancellationToken ct)
    {
        if (actor?.UserId is not Guid id) return null;
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, ct);
        return user != null && AccountEligibility.CanSignIn(user) &&
            await sessions.ValidTokenAsync(id, actor.GrantId, actor.TokenId, ct)
            ? user : null;
    }

    public async Task<Result<AccountDetails>> CurrentAsync(CancellationToken ct)
    {
        var user = await CurrentUserAsync(ct);
        return user == null ? Result.Failure<AccountDetails>(Error.Forbidden) :
            Result.Success(new AccountDetails(user.Id, user.Email!, user.EmailConfirmed, user.TwoFactorEnabled, user.PasswordHash != null));
    }

    public async Task<Result<IReadOnlyList<SessionSummary>>> ListAsync(int page, CancellationToken ct)
    {
        if (await CurrentUserAsync(ct) is not { Id: var id })
            return Result.Failure<IReadOnlyList<SessionSummary>>(Error.Forbidden);
        // Expired cookies may still own live offline authorizations.
        return Result.Success<IReadOnlyList<SessionSummary>>(await db.Database.SqlQuery<SessionSummary>($"""
            SELECT s."Id", s."AuthenticatedAtUtc", s."ExpiresAtUtc", s."AuthenticationMethod"
            FROM "UserSessions" s WHERE s."UserId" = {id} AND s."RevokedAtUtc" IS NULL
            AND (s."ExpiresAtUtc" > statement_timestamp() OR EXISTS (
                SELECT FROM "OpenIddictAuthorizations" a JOIN "OpenIddictTokens" t ON t."AuthorizationId" = a."Id"
                WHERE a."Subject" = {id.ToString()} AND a."Status" = 'valid'
                AND a."Properties"::jsonb ->> 'identity_session' = replace(s."Id"::text, '-', '')
                AND t."Status" = 'valid' AND t."ExpirationDate" > statement_timestamp()))
            ORDER BY s."AuthenticatedAtUtc" DESC, s."Id" LIMIT 50 OFFSET {(page - 1) * 50}
            """).ToListAsync(ct));
    }

    public async Task<Result> RevokeAsync(Guid? sessionId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (actor?.UserId is not Guid id || await sessions.LockAsync(id, ct) is not { } user ||
            !AccountEligibility.CanSignIn(user) || !await sessions.ValidTokenAsync(id, actor.GrantId, actor.TokenId, ct))
            return Result.Failure(Error.Forbidden);
        if (sessionId.HasValue)
            await sessions.RevokeAsync(id, sessionId.Value, ct);
        else
            await sessions.LogoutAllAsync(user, ct);
        await tx.CommitAsync(ct);
        return Result.Success();
    }
}
