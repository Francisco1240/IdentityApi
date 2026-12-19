using System.Text;
using Application.Abstractions.Email;
using Persistence.Email;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Persistence.Identity;

internal sealed class ConfirmationEmailDelivery(
    UserManager<ApplicationUser> users,
    IConfirmationEmailSender sender, ApplicationDbContext db,
    ConfirmationEmailAttemptLimiter limiter) : IConfirmationEmailDelivery
{
    internal static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(30);

    public async Task<Outcome> SendReservedAsync(Guid jobId, Guid lockId, CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        if (jobId == Guid.Empty || lockId == Guid.Empty)
            return Outcome.Ineligible;

        using var budget = new CancellationTokenSource(DeliveryTimeout);
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, budget.Token);
        ApplicationUser? user;
        string code;
        try
        {
            // The expiry snapshot identifies the registration generation, even across renewals.
            var eligible = from job in db.Set<ConfirmationEmailJob>()
                           join account in users.Users.AsNoTracking() on job.UserId equals account.Id
                           where job.Id == jobId && job.LockId == lockId &&
                               job.Status == ConfirmationEmailJobStatus.Processing &&
                               job.LockedUntilUtc > DateTimeOffset.UtcNow &&
                               job.RegistrationExpiresAtUtc > DateTimeOffset.UtcNow &&
                               account.RegistrationExpiresAtUtc == job.RegistrationExpiresAtUtc &&
                               !account.EmailConfirmed && account.PasswordHash == null
                           select account;
            user = await eligible.SingleOrDefaultAsync(lookup.Token);
            if (user is null || string.IsNullOrWhiteSpace(user.Email))
                return Outcome.Ineligible;

            var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, AccountActivationService.Purpose);
            code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
            lookup.Token.ThrowIfCancellationRequested();
        }
        catch (Exception)
        {
            stoppingToken.ThrowIfCancellationRequested();
            return Outcome.TransientFailure;
        }

        // A failed or ambiguous database commit must never reach SMTP. The worker
        // handles persistence errors independently from transport failures.
        using var authorization = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token);
        authorization.CancelAfter(TimeSpan.FromSeconds(5));
        var decision = await limiter.AuthorizeAsync(jobId, lockId, user, authorization.Token);
        if (decision != AttemptAuthorization.Granted)
            return decision == AttemptAuthorization.Deferred ? Outcome.Deferred : Outcome.Ineligible;

        try
        {
            // Drain a committed send on shutdown within the original delivery budget.
            return await sender.SendAsync(user.Email, user.Id, code, budget.Token);
        }
        catch (Exception)
        {
            return Outcome.DeliveryUnknown;
        }
    }
}
