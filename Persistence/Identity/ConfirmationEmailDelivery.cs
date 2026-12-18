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

    public Task<Result> SendByIdAsync(Guid userId, CancellationToken cancellationToken) =>
        DeliverAsync(userId, null, cancellationToken);

    public Task<Result> ResendAsync(string email, CancellationToken cancellationToken) =>
        DeliverAsync(null, email, cancellationToken);

    private async Task<Result> DeliverAsync(Guid? userId, string? email, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(DeliveryTimeout);

        Result result;
        try
        {
            var user = await FindPendingUserAsync(userId, email, budget.Token);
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

    private async Task<ApplicationUser?> FindPendingUserAsync(
        Guid? userId, string? email, CancellationToken cancellationToken)
    {
        // Read persisted values even if this scope tracks an edited or stale account.
        var now = clock.GetUtcNow();
        var pending = users.Users.AsNoTracking().Where(user => !user.EmailConfirmed &&
            user.PasswordHash == null && user.RegistrationExpiresAtUtc > now);
        if (userId is Guid id)
        {
            if (id == Guid.Empty)
                return null;

            return await pending.SingleOrDefaultAsync(user => user.Id == id, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var normalized = users.NormalizeEmail(email);
        return await pending.SingleOrDefaultAsync(user => user.NormalizedEmail == normalized, cancellationToken);
    }
}
