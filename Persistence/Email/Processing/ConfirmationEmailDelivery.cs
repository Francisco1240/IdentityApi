using System.Text;
using Application.Abstractions.Email;
using Persistence.Identity;
using Persistence.Identity.Registration;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Persistence.Email.Processing;

internal sealed class ConfirmationEmailDelivery(
    UserManager<ApplicationUser> users,
    IConfirmationEmailSender sender, ApplicationDbContext db,
    ConfirmationEmailAttemptLimiter limiter, TimeProvider clock, SecurityMail security) : IConfirmationEmailDelivery
{
    internal static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(30);

    public async Task<Outcome> SendReservedAsync(Guid jobId, Guid lockId, CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        if (jobId == Guid.Empty || lockId == Guid.Empty)
            return Outcome.Ineligible;

        using var budget = new CancellationTokenSource(DeliveryTimeout, clock);
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, budget.Token);
        for (var preparation = 1; preparation <= 2; preparation++)
        {
            ApplicationUser user;
            ConfirmationEmailJob job;
            string code, recipient;
            try
            {
                lookup.Token.ThrowIfCancellationRequested();
                // Read a fresh registration and lease on each pass, without tracking partial results.
                var eligible = from candidate in db.Set<ConfirmationEmailJob>()
                               join account in users.Users on candidate.UserId equals account.Id
                               where candidate.Id == jobId && candidate.LockId == lockId &&
                                   candidate.Status == ConfirmationEmailJobStatus.Processing &&
                                   candidate.LockedUntilUtc > DateTimeOffset.UtcNow &&
                                   candidate.ExpiresAtUtc > DateTimeOffset.UtcNow
                               select new { Job = candidate, User = account };
                var item = await eligible.AsNoTracking().SingleOrDefaultAsync(lookup.Token);
                if (item is null || string.IsNullOrWhiteSpace(item.User.Email)) return Outcome.Ineligible;
                job = item.Job;
                user = item.User;
                lookup.Token.ThrowIfCancellationRequested();
                if (job.Purpose == EmailPurpose.Activation)
                {
                    if (user.EmailConfirmed || user.PasswordHash != null || user.RegistrationExpiresAtUtc != job.ExpiresAtUtc)
                        return Outcome.Ineligible;
                    recipient = user.Email;
                    var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, AccountActivationService.Purpose);
                    code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
                }
                else
                {
                    var message = await security.PrepareAsync(job, user, lookup.Token);
                    if (message is null) return Outcome.Ineligible;
                    (recipient, code) = message.Value;
                }
                lookup.Token.ThrowIfCancellationRequested();
            }
            catch (Exception error)
            {
                stoppingToken.ThrowIfCancellationRequested();
                var expired = budget.IsCancellationRequested;
                var transient = CanRetryPreparation(error);
                ConfirmationEmailMetrics.PreparationFailures.Add(1, new KeyValuePair<string, object?>(
                    "category", expired ? "timeout" : transient ? "transient" : "permanent"));
                if (expired) return Outcome.TransientFailure;
                if (!transient) return Outcome.PermanentFailure;
                continue;
            }

            return await AuthorizeAndSendAsync(job, lockId, user, recipient, code, lookup.Token, budget.Token);
        }
        return Outcome.TransientFailure;
    }

    private static bool CanRetryPreparation(Exception error)
    {
        // EF's non-retrying execution strategy can wrap a transient provider error.
        if (error is InvalidOperationException { InnerException: NpgsqlException provider })
            error = provider;
        return error is NpgsqlException { IsTransient: true }
            or PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled };
    }

    private async Task<Outcome> AuthorizeAndSendAsync(ConfirmationEmailJob job, Guid lockId, ApplicationUser user, string recipient,
        string code, CancellationToken lookup, CancellationToken budget)
    {
        // A failed or ambiguous database commit must never reach SMTP. The worker
        // handles persistence errors independently from transport failures.
        using var authorization = CancellationTokenSource.CreateLinkedTokenSource(lookup);
        authorization.CancelAfter(TimeSpan.FromSeconds(5));
        var decision = await limiter.AuthorizeAsync(job, lockId, user, recipient, authorization.Token);
        if (decision != AttemptAuthorization.Granted)
            return decision == AttemptAuthorization.Deferred ? Outcome.Deferred : Outcome.Ineligible;

        try
        {
            // Drain a committed send on shutdown within the original delivery budget.
            return await sender.SendAsync(recipient, user.Id, code, budget, job.Purpose);
        }
        catch (Exception)
        {
            return Outcome.DeliveryUnknown;
        }
    }
}
