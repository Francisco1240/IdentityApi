using System.Text;
using Application.Abstractions.Email;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Persistence.Identity;

internal sealed class ConfirmationEmailDelivery(
    UserManager<ApplicationUser> users,
    IConfirmationEmailSender sender, TimeProvider clock) : IConfirmationEmailDelivery
{
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(30);

    public async Task<Result> SendByIdAsync(Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (userId == Guid.Empty)
            return Result.Success();

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(DeliveryTimeout);

        Result result;
        try
        {
            var now = clock.GetUtcNow();
            var user = await users.Users.AsNoTracking().SingleOrDefaultAsync(u =>
                u.Id == userId && !u.EmailConfirmed && u.PasswordHash == null &&
                u.RegistrationExpiresAtUtc > now, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            if (user is null || string.IsNullOrWhiteSpace(user.Email))
            {
                return Result.Success();
            }

            var token = await users.GenerateUserTokenAsync(user, TokenOptions.DefaultProvider, AccountActivationService.Purpose);
            budget.Token.ThrowIfCancellationRequested();
            var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

            result = await sender.SendAsync(user.Email, user.Id, code, budget.Token);
        }
        catch (Exception)
        {
            // Store, token provider and SMTP exceptions can contain sensitive data.
            cancellationToken.ThrowIfCancellationRequested();
            return Result.Failure(ConfirmationEmailErrors.DeliveryFailed);
        }

        // Preserve success if SMTP accepted the message just before cancellation.
        if (result.IsSuccess)
            return Result.Success();

        cancellationToken.ThrowIfCancellationRequested();
        return Result.Failure(ConfirmationEmailErrors.DeliveryFailed);
    }
}
