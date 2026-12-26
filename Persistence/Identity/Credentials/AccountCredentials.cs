using Application.Users;
using Application.Abstractions.Email;
using Application.Administration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Persistence.Email;
using Persistence.Identity.Credentials;

namespace Persistence.Identity;

public sealed class AccountCredentials(ApplicationDbContext db, UserManager<ApplicationUser> users,
    SessionRevocationService sessions, SecurityMail mail, RecipientKeyGenerator keys,
    IConfirmationEmailAdmission admission, ConfirmationEmailAttemptLimiter recovery,
    IOptions<ConfirmationEmailPolicyOptions> policy, IPasswordHasher<ApplicationUser> hasher)
{
    private static readonly ApplicationUser Dummy = new();
    private static readonly string DummyHash = new PasswordHasher<ApplicationUser>()
        .HashPassword(Dummy, Guid.NewGuid().ToString());

    public void RejectPassword(string? password) =>
        hasher.VerifyHashedPassword(Dummy, DummyHash, password ?? "");

    public Task<bool> PrivilegedAsync(Guid id, CancellationToken ct) =>
        db.UserRoles.AnyAsync(m => m.UserId == id && (m.RoleId == ProtectedRoles.Root || m.RoleId == ProtectedRoles.Admin), ct);

    public async Task<bool> VerifyAsync(ApplicationUser user, string? password, string? factor)
    {
        if (!AccountEligibility.CanSignIn(user)) return false;
        if (password is not { Length: > 0 and <= PasswordPolicy.MaximumInputLength } || !await users.CheckPasswordAsync(user, password) ||
            user.TwoFactorEnabled && !await VerifyFactorAsync(user, factor))
        {
            await users.AccessFailedAsync(user);
            return false;
        }
        return (await users.ResetAccessFailedCountAsync(user)).Succeeded;
    }

    private Task<bool> VerifyFactorAsync(ApplicationUser user, string? factor) =>
        factor is { Length: 6 } && factor.All(char.IsAsciiDigit)
            ? users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, factor)
            : Task.FromResult(false);

    public async Task<bool> ChangePasswordAsync(ApplicationUser user, string password, string next, CancellationToken ct)
    {
        if (password == next || !(await users.ChangePasswordAsync(user, password, next)).Succeeded) return false;
        await ChangedAsync(user, "password.changed", EmailPurpose.PasswordChanged, ct, rotateStamp: false);
        return true;
    }

    internal async Task ChangedAsync(ApplicationUser user, string action, EmailPurpose purpose, CancellationToken ct,
        bool rotateStamp = true)
    {
        // Identity already rotates the stamp on password/email mutation. MFA must also invalidate pending proofs.
        await sessions.RevokeAllAsync(user, action, ct, rotate: rotateStamp);
        mail.Notify(user.Id, user.Email!, action, purpose);
        await db.SaveChangesAsync(ct);
    }

    public async Task RequestResetAsync(string email, CancellationToken ct)
    {
        await using var tx = await admission.TryBeginAsync(ct);
        if (tx is null) return;
        var normalized = users.NormalizeEmail(email);
        var user = await db.Users.FromSql($"""
            SELECT * FROM "AspNetUsers" WHERE "NormalizedEmail" = {normalized} FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        var blocked = await recovery.RecoveryRestrictionAsync(email, ct);
        if (user is null || !AccountEligibility.Active(user) || blocked != null) return;
        var now = DateTimeOffset.UtcNow;
        var jobs = db.Set<ConfirmationEmailJob>().Where(j => j.UserId == user.Id &&
            j.Purpose == EmailPurpose.PasswordRecovery && (j.Status == ConfirmationEmailJobStatus.Pending ||
            j.Status == ConfirmationEmailJobStatus.Processing));
        await jobs.Where(j => j.ExpiresAtUtc <= now && j.Status == ConfirmationEmailJobStatus.Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, ConfirmationEmailJobStatus.Cancelled)
                .SetProperty(j => j.CompletedAtUtc, now), ct);
        if (await jobs.AnyAsync(ct)) return;
        db.Add(new ConfirmationEmailJob
        {
            UserId = user.Id, Purpose = EmailPurpose.PasswordRecovery, CredentialVersion = keys.Version(user.SecurityStamp!),
            CreatedAtUtc = now, NextAttemptAtUtc = now, ExpiresAtUtc = now.AddMinutes(30)
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<bool> ResetAsync(string? value, string next, string? factor, CancellationToken ct)
    {
        if (mail.Read(value) is not { Purpose: EmailPurpose.PasswordRecovery } ticket) return false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await sessions.LockAsync(ticket.UserId, ct);
        if (user is null || !AccountEligibility.CanSignIn(user) || mail.Read(value) is null ||
            !await users.VerifyUserTokenAsync(user, users.Options.Tokens.PasswordResetTokenProvider,
                UserManager<ApplicationUser>.ResetPasswordTokenPurpose, ticket.Token)) return false;
        if (user.TwoFactorEnabled && !await VerifyFactorAsync(user, factor))
        {
            await users.AccessFailedAsync(user);
            await tx.CommitAsync(ct);
            return false;
        }
        if (!(await users.ResetPasswordAsync(user, ticket.Token, next)).Succeeded) return false;
        await ChangedAsync(user, "password.reset", EmailPurpose.PasswordChanged, ct, rotateStamp: false);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> RequestEmailAsync(Guid id, Guid sid, string stamp, string email,
        DateTimeOffset validUntil, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ConfirmationEmailAdmission.LockProducersAsync(db, ct);
        var user = await sessions.LockAsync(id, ct);
        if (user is null || !AccountEligibility.CanSignIn(user) || DateTimeOffset.UtcNow >= validUntil ||
            user.SecurityStamp != stamp || users.NormalizeEmail(email) == user.NormalizedEmail ||
            !await db.Set<UserSession>().AnyAsync(s => s.UserId == id && s.Id == sid &&
                s.RevokedAtUtc == null && s.ExpiresAtUtc > DateTimeOffset.UtcNow, ct)) return false;
        var now = DateTimeOffset.UtcNow;
        if (await db.Set<SecurityAuditEvent>().CountAsync(a => a.UserId == id && a.Action == "email.requested" &&
                a.OccurredAtUtc > now.AddHours(-1), ct) >= policy.Value.EmailChangeHourlyLimit) return false;
        var privileged = await PrivilegedAsync(id, ct);
        var change = mail.Request(user, email, privileged, now);
        await mail.CancelChallengesAsync(id, includePasswordReset: false, ct);
        if (await ConfirmationEmailAdmission.FullAsync(db, policy.Value.MaxActiveJobs, privileged ? 2 : 1, false, ct))
            return false;
        db.Add(change);
        void Add(EmailPurpose purpose) => db.Add(new ConfirmationEmailJob
        {
            UserId = id, RelatedRequestId = change.Id, Purpose = purpose, CredentialVersion = change.CredentialVersion,
            CreatedAtUtc = now, NextAttemptAtUtc = now, ExpiresAtUtc = change.ExpiresAtUtc
        });
        Add(EmailPurpose.ConfirmEmailChange);
        if (privileged)
        {
            Add(EmailPurpose.ApproveEmailChange);
            db.Add(new SecurityAuditEvent { Action = "email.requested", ActorId = id, UserId = id, Client = "account" });
        }
        else mail.Notify(id, user.Email!, "email.requested", EmailPurpose.EmailChangeRequested);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> ConfirmEmailAsync(string? value, CancellationToken ct)
    {
        if (mail.Read(value) is not { Purpose: EmailPurpose.ConfirmEmailChange or EmailPurpose.ApproveEmailChange } ticket)
            return false;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await sessions.LockAsync(ticket.UserId, ct);
        if (user is null || !AccountEligibility.CanSignIn(user) || mail.Read(value) is null) return false;
        var change = await db.Set<PendingEmailChange>().SingleOrDefaultAsync(p =>
            p.UserId == user.Id && p.Id == ticket.RequestId && p.ExpiresAtUtc > DateTimeOffset.UtcNow, ct);
        if (change is null || !keys.Version(user.SecurityStamp!).SequenceEqual(change.CredentialVersion)) return false;
        var address = mail.NewAddress(change);
        var now = DateTimeOffset.UtcNow;
        if (ticket.Purpose == EmailPurpose.ApproveEmailChange)
        {
            if (!change.RequiresCurrentEmailConfirmation || change.CurrentEmailConfirmedAtUtc.HasValue ||
                !await users.VerifyUserTokenAsync(user, AccountTokenProvider.NameId, SecurityMail.Approval(change.Id),
                    ticket.Token)) return false;
            change.CurrentEmailConfirmedAtUtc = now;
        }
        else
        {
            if (change.NewEmailConfirmedAtUtc.HasValue || !await users.VerifyUserTokenAsync(user,
                users.Options.Tokens.ChangeEmailTokenProvider, UserManager<ApplicationUser>.GetChangeEmailTokenPurpose(address),
                ticket.Token)) return false;
            change.NewEmailConfirmedAtUtc = now;
        }
        if (change.NewEmailConfirmedAtUtc.HasValue &&
            (!change.RequiresCurrentEmailConfirmation || change.CurrentEmailConfirmedAtUtc.HasValue))
        {
            if (!change.RequiresCurrentEmailConfirmation && await PrivilegedAsync(user.Id, ct)) return false;
            var old = user.Email!;
            // Both approvals are durable facts for this exact request. Never store either token.
            var proof = ticket.Purpose == EmailPurpose.ConfirmEmailChange ? ticket.Token :
                await users.GenerateChangeEmailTokenAsync(user, address);
            try
            {
                if (!(await users.ChangeEmailAsync(user, address, proof)).Succeeded ||
                    !(await users.SetUserNameAsync(user, address)).Succeeded) return false;
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return false;
            }
            mail.Notify(user.Id, old, "email.previous", EmailPurpose.EmailChanged);
            await ChangedAsync(user, "email.changed", EmailPurpose.EmailChanged, ct, rotateStamp: false);
        }
        else await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
