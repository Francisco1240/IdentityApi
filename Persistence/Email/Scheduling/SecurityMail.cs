using System.Security.Cryptography;
using System.Text.Json;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Persistence.Identity;
using Persistence.Identity.Credentials;

namespace Persistence.Email;

public sealed class SecurityMail(ApplicationDbContext db, IDataProtectionProvider protection,
    RecipientKeyGenerator keys, IOptions<ConfirmationEmailPolicyOptions> policy, UserManager<ApplicationUser> users)
{
    private IDataProtector Address(Guid user, Guid request) =>
        protection.CreateProtector("IdentityApi.Mailbox.v1", user.ToString(), request.ToString());

    internal string NewAddress(PendingEmailChange change) =>
        Address(change.UserId, change.Id).Unprotect(change.ProtectedEmail);

    internal PendingEmailChange Request(ApplicationUser user, string email, bool privileged, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        return new PendingEmailChange
        {
            Id = id, UserId = user.Id, CreatedAtUtc = now, ExpiresAtUtc = now.AddMinutes(30),
            ProtectedEmail = Address(user.Id, id).Protect(email), CredentialVersion = keys.Version(user.SecurityStamp!),
            RequiresCurrentEmailConfirmation = privileged
        };
    }

    // The caller holds the account lock. Keep attempt history for quotas and uncertain delivery recovery.
    internal async Task CancelChallengesAsync(Guid userId, bool includePasswordReset, CancellationToken ct)
    {
        await db.Set<PendingEmailChange>().Where(p => p.UserId == userId).ExecuteDeleteAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "ConfirmationEmailJobs" SET "Status" = 4, "CompletedAtUtc" = clock_timestamp(),
                "LockId" = NULL, "LockedUntilUtc" = NULL
            WHERE "UserId" = {userId} AND "Status" IN (0,1)
              AND ("Purpose" IN ({(short)EmailPurpose.ConfirmEmailChange}, {(short)EmailPurpose.ApproveEmailChange})
                   OR ({includePasswordReset} AND "Purpose" = {(short)EmailPurpose.PasswordRecovery}))
            """, ct);
    }

    public void Notify(Guid user, string address, string action, EmailPurpose purpose, Guid? actor = null,
        string client = "account")
    {
        var id = Guid.NewGuid();
        db.Add(new SecurityAuditEvent
        {
            Id = id, UserId = user, ActorId = actor ?? user, Client = client, Action = action,
            PendingNotification = purpose, ProtectedRecipient = Address(user, id).Protect(address)
        });
    }

    // Even when the queue is full, the audit event retains a durable obligation.
    // Transfer it under the same producer lock and active-job limit as registration.
    public async Task PromoteAsync(CancellationToken ct)
    {
        if (!await db.Set<SecurityAuditEvent>().AnyAsync(e => e.PendingNotification != null &&
            db.Users.Any(u => u.Id == e.UserId), ct)) return;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ConfirmationEmailAdmission.LockProducersAsync(db, ct);
        if (await ConfirmationEmailAdmission.FullAsync(db, policy.Value.MaxActiveJobs, 1, true, ct)) return;
        await db.Database.ExecuteSqlRawAsync("""
            WITH pending AS (
                SELECT e."Id" FROM "SecurityAuditEvents" e JOIN "AspNetUsers" u ON u."Id" = e."UserId"
                WHERE e."PendingNotification" IS NOT NULL
                ORDER BY e."OccurredAtUtc", e."Id" LIMIT 1 FOR UPDATE OF e SKIP LOCKED
            ), inserted AS (
                INSERT INTO "ConfirmationEmailJobs" ("Id", "UserId", "Purpose", "RelatedRequestId",
                    "ProtectedRecipient", "CreatedAtUtc", "NextAttemptAtUtc", "RegistrationExpiresAtUtc", "Status")
                SELECT e."Id", e."UserId", e."PendingNotification", e."Id", e."ProtectedRecipient",
                    statement_timestamp(), statement_timestamp(), statement_timestamp() + interval '7 days', 0
                FROM "SecurityAuditEvents" e JOIN pending p ON e."Id" = p."Id" RETURNING "Id"
            )
            UPDATE "SecurityAuditEvents" SET "PendingNotification" = NULL, "ProtectedRecipient" = NULL
            WHERE "Id" IN (SELECT "Id" FROM inserted)
            """, ct);
        await tx.CommitAsync(ct);
    }

    internal sealed record Ticket(Guid UserId, Guid? RequestId, EmailPurpose Purpose, string Token)
    {
        public override string ToString() => nameof(Ticket);
    }

    private ITimeLimitedDataProtector Tickets =>
        protection.CreateProtector("IdentityApi.SecurityMail.v1").ToTimeLimitedDataProtector();

    internal Ticket? Read(string? value)
    {
        if (value is not { Length: > 0 and <= 4096 }) return null;
        try { return JsonSerializer.Deserialize<Ticket>(Tickets.Unprotect(value)); }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException) { return null; }
    }

    internal static string Approval(Guid id) => "ApproveEmailChange:" + id.ToString("N");

    internal async Task<(string Recipient, string Code)?> PrepareAsync(ConfirmationEmailJob job, ApplicationUser user,
        CancellationToken ct)
    {
        if (job.Purpose >= EmailPurpose.PasswordChanged)
            return (Address(user.Id, job.RelatedRequestId!.Value).Unprotect(job.ProtectedRecipient!), "");
        if (!AccountEligibility.Active(user) || !keys.Version(user.SecurityStamp!).SequenceEqual(job.CredentialVersion!))
            return null;
        var recipient = user.Email!;
        string token;
        if (job.Purpose == EmailPurpose.PasswordRecovery)
            token = await users.GeneratePasswordResetTokenAsync(user);
        else
        {
            var change = await db.Set<PendingEmailChange>().AsNoTracking()
                .SingleOrDefaultAsync(p => p.UserId == user.Id && p.Id == job.RelatedRequestId &&
                    p.ExpiresAtUtc > DateTimeOffset.UtcNow, ct);
            if (change is null || !change.CredentialVersion.SequenceEqual(job.CredentialVersion!)) return null;
            if (job.Purpose == EmailPurpose.ConfirmEmailChange)
            {
                recipient = NewAddress(change);
                token = await users.GenerateChangeEmailTokenAsync(user, recipient);
            }
            else
                token = await users.GenerateUserTokenAsync(user, AccountTokenProvider.NameId, Approval(change.Id));
        }
        var ticket = new Ticket(user.Id, job.RelatedRequestId, job.Purpose, token);
        return (recipient, Tickets.Protect(JsonSerializer.Serialize(ticket), job.ExpiresAtUtc));
    }
}
