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
    IConfirmationEmailSender sender, ApplicationDbContext db) : IConfirmationEmailDelivery
{
    internal static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(30);

    public async Task<Outcome> SendReservedAsync(Guid jobId, Guid lockId, CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        if (jobId == Guid.Empty || lockId == Guid.Empty)
            return Outcome.Ineligible;

        using var budget = new CancellationTokenSource(DeliveryTimeout);
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, budget.Token);
        var sending = false;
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
            var user = await eligible.SingleOrDefaultAsync(lookup.Token);
            if (user is null || string.IsNullOrWhiteSpace(user.Email))
                return Outcome.Ineligible;

            var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, AccountActivationService.Purpose);
            var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));
            if (!await eligible.AnyAsync(u => u.SecurityStamp == user.SecurityStamp && u.Email == user.Email, lookup.Token))
                return Outcome.Ineligible;

            // Drain an in-flight send on shutdown, within the original delivery budget.
            lookup.Token.ThrowIfCancellationRequested();
            sending = true;
            return await sender.SendAsync(user.Email, user.Id, code, budget.Token);
        }
        catch (Exception)
        {
            // Never propagate provider or SMTP diagnostics to the host.
            if (sending)
                return Outcome.DeliveryUnknown;

            stoppingToken.ThrowIfCancellationRequested();
            return Outcome.TransientFailure;
        }
    }
}
