using System.Text;
using Application.Abstractions.Identity;
using Application.Users.ConfirmEmail;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Persistence.Identity;

internal sealed class EmailConfirmationService(UserManager<ApplicationUser> users, ApplicationDbContext context)
    : IEmailConfirmationService
{
    private const int MaxCodeLength = 4096;

    public async Task<Result> ConfirmAsync(Guid userId, string code, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = DecodeToken(code);
        if (userId == Guid.Empty || token is null)
        {
            return EmailConfirmationErrors.InvalidLink();
        }

        // FindByIdAsync can reuse an entity with an obsolete security stamp in a long-lived scope.
        var tracked = context.Users.Local.FindEntry(userId);
        if (tracked is not null)
        {
            if (tracked.State != EntityState.Unchanged)
            {
                return Result.Failure(EmailConfirmationErrors.Failed);
            }

            await tracked.ReloadAsync(cancellationToken);
        }

        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            return EmailConfirmationErrors.InvalidLink();
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (user.EmailConfirmed)
        {
            return await VerifyRepeatAsync(user, token);
        }

        return await ConfirmPendingAsync(user, token);
    }

    private async Task<Result> ConfirmPendingAsync(ApplicationUser user, string token)
    {
        var email = user.Email;
        IdentityResult? result = null;
        try
        {
            result = await users.ConfirmEmailAsync(user, token);
        }
        finally
        {
            // Identity sets EmailConfirmed before saving, even when the write later fails.
            if (result?.Succeeded != true)
            {
                context.Entry(user).State = EntityState.Detached;
            }
        }

        if (result.Succeeded)
        {
            return Result.Success();
        }

        var errors = result.Errors.ToArray();
        if (errors is [{ Code: "InvalidToken" }])
        {
            return EmailConfirmationErrors.InvalidLink();
        }

        if (errors is not [{ Code: "ConcurrencyFailure" }])
        {
            return Result.Failure(EmailConfirmationErrors.Failed);
        }

        // Accept a concurrent winner only after checking the persisted account and token again.
        var current = await users.FindByIdAsync(user.Id.ToString());
        if (current is null || current.Email != email)
        {
            return EmailConfirmationErrors.InvalidLink();
        }

        return await VerifyRepeatAsync(current, token);
    }

    private async Task<Result> VerifyRepeatAsync(ApplicationUser user, string token)
    {
        var valid = await users.VerifyUserTokenAsync(user, users.Options.Tokens.EmailConfirmationTokenProvider,
            UserManager<ApplicationUser>.ConfirmEmailTokenPurpose, token);

        if (!valid)
        {
            return EmailConfirmationErrors.InvalidLink();
        }

        return user.EmailConfirmed ? Result.Success() : Result.Failure(EmailConfirmationErrors.Failed);
    }

    private static string? DecodeToken(string code)
    {
        // Bound decoding work before querying the store. Identity emits a Base64 token inside Base64Url.
        if (code is null || code.Length > MaxCodeLength || string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        try
        {
            var bytes = WebEncoders.Base64UrlDecode(code);
            if (WebEncoders.Base64UrlEncode(bytes) != code)
            {
                return null;
            }

            var token = Encoding.UTF8.GetString(bytes);
            var canonical = Convert.ToBase64String(Convert.FromBase64String(token));
            return canonical == token ? token : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
