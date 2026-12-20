using System.Text;
using Application.Abstractions.Email;
using Persistence.Email;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Persistence.Identity;

internal sealed class ConfirmationEmailDelivery(
    UserManager<ApplicationUser> users,
    IConfirmationEmailSender sender, ApplicationDbContext db,
    ConfirmationEmailAttemptLimiter limiter, TimeProvider clock) : IConfirmationEmailDelivery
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
            ApplicationUser? user;
            string code;
            try
            {
                lookup.Token.ThrowIfCancellationRequested();
                // Read a fresh registration and lease on each pass, without tracking partial results.
                var eligible = from job in db.Set<ConfirmationEmailJob>()
                               join account in users.Users on job.UserId equals account.Id
                               where job.Id == jobId && job.LockId == lockId &&
                                   job.Status == ConfirmationEmailJobStatus.Processing &&
                                   job.LockedUntilUtc > DateTimeOffset.UtcNow &&
                                   job.RegistrationExpiresAtUtc > DateTimeOffset.UtcNow &&
                                   account.RegistrationExpiresAtUtc == job.RegistrationExpiresAtUtc &&
                                   !account.EmailConfirmed && account.PasswordHash == null
                               select account;
                user = await eligible.AsNoTracking().SingleOrDefaultAsync(lookup.Token);
                if (user is null || string.IsNullOrWhiteSpace(user.Email))
                    return Outcome.Ineligible;

                lookup.Token.ThrowIfCancellationRequested();
                var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, AccountActivationService.Purpose);
                code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
                lookup.Token.ThrowIfCancellationRequested();
            }
            catch (Exception error)
            {
                stoppingToken.ThrowIfCancellationRequested();
                if (budget.IsCancellationRequested || !CanRetryPreparation(error))
                    break;
                continue;
            }

            return await AuthorizeAndSendAsync(jobId, lockId, user, code, lookup.Token, budget.Token);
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

    private async Task<Outcome> AuthorizeAndSendAsync(Guid jobId, Guid lockId, ApplicationUser user,
        string code, CancellationToken lookup, CancellationToken budget)
    {
        // A failed or ambiguous database commit must never reach SMTP. The worker
        // handles persistence errors independently from transport failures.
        using var authorization = CancellationTokenSource.CreateLinkedTokenSource(lookup);
        authorization.CancelAfter(TimeSpan.FromSeconds(5));
        var decision = await limiter.AuthorizeAsync(jobId, lockId, user, authorization.Token);
        if (decision != AttemptAuthorization.Granted)
            return decision == AttemptAuthorization.Deferred ? Outcome.Deferred : Outcome.Ineligible;

        try
        {
            // Drain a committed send on shutdown within the original delivery budget.
            return await sender.SendAsync(user.Email!, user.Id, code, budget);
        }
        catch (Exception)
        {
            return Outcome.DeliveryUnknown;
        }
    }
}
