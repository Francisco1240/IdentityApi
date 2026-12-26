using System.Text;
using Application.Abstractions.Identity;
using Application.Users.ActivateAccount;
using Application.Users.RegisterUser;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Persistence.Identity.Registration;

internal sealed class AccountActivationService(UserManager<ApplicationUser> users, ApplicationDbContext context, TimeProvider clock)
    : IAccountActivationService
{
    internal const string Purpose = "IdentityApi.AccountActivation.v1";
    private const int MaxCodeLength = 4096;

    public async Task<Result> ActivateAsync(Guid userId, string code, string? password, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var token = DecodeToken(code);
        if (userId == Guid.Empty || token is null)
        {
            return AccountActivationErrors.InvalidLink();
        }

        // FindByIdAsync can reuse an entity with an obsolete security stamp in a long-lived scope.
        var tracked = context.Users.Local.FindEntry(userId);
        if (tracked is not null)
        {
            if (tracked.State != EntityState.Unchanged)
            {
                return Result.Failure(AccountActivationErrors.Failed);
            }

            await tracked.ReloadAsync(cancellationToken);
        }

        var user = await users.FindByIdAsync(userId.ToString());
        if (user is null || !Eligible(user) ||
            !await users.VerifyUserTokenAsync(user, TokenOptions.DefaultProvider, Purpose, token))
            return AccountActivationErrors.InvalidLink();

        if (string.IsNullOrEmpty(password))
            return ValidationResult.WithErrors([RegistrationErrors.PasswordRequired]);

        cancellationToken.ThrowIfCancellationRequested();
        // AddPasswordAsync validates, hashes, rotates the security stamp and saves all fields
        // in a single optimistic update. Never persist confirmation separately.
        var expires = user.RegistrationExpiresAtUtc;
        var stamp = user.SecurityStamp;
        var version = user.ConcurrencyStamp;
        IdentityResult? result = null;
        try
        {
            user.EmailConfirmed = true;
            user.RegistrationExpiresAtUtc = null;
            result = await users.AddPasswordAsync(user, password);
        }
        finally
        {
            if (result?.Succeeded != true)
            {
                context.Entry(user).State = EntityState.Detached;
                user.EmailConfirmed = false;
                user.RegistrationExpiresAtUtc = expires;
                user.PasswordHash = null;
                user.SecurityStamp = stamp;
                user.ConcurrencyStamp = version;
            }
        }

        if (result.Succeeded)
            return Result.Success();

        var errors = result.Errors.ToArray();
        if (errors is [{ Code: "ConcurrencyFailure" }])
        {
            var current = await users.FindByIdAsync(userId.ToString());
            if (current is null || !Eligible(current) || current.Email != user.Email ||
                !await users.VerifyUserTokenAsync(current, TokenOptions.DefaultProvider, Purpose, token))
                return AccountActivationErrors.InvalidLink();
        }

        return errors switch
        {
            [{ Code: "PasswordCompromised" }] => ValidationResult.WithErrors([AccountActivationErrors.Compromised]),
            [{ Code: "PasswordTooShort" }] => ValidationResult.WithErrors([RegistrationErrors.PasswordTooShort]),
            [{ Code: "PasswordTooLong" }] => ValidationResult.WithErrors([RegistrationErrors.PasswordTooLong]),
            _ => Result.Failure(AccountActivationErrors.Failed)
        };
    }

    private bool Eligible(ApplicationUser user) =>
        !user.EmailConfirmed && user.PasswordHash is null && !string.IsNullOrWhiteSpace(user.Email)
        && user.RegistrationExpiresAtUtc > clock.GetUtcNow();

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
