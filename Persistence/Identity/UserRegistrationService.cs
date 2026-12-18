using Application.Abstractions.Identity;
using Application.Users.RegisterUser;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Persistence.Identity;

internal sealed class UserRegistrationService(UserManager<ApplicationUser> users, ApplicationDbContext context,
    TimeProvider clock, IOptions<RegistrationOptions> settings)
    : IUserRegistrationService
{
    public async Task<Result<RegisterUserResponse>> RegisterAsync(
        string email,
        CancellationToken cancellationToken)
    {
        // UserManager.CreateAsync has no CancellationToken parameter. Do not report cancellation
        // after a successful write, which could cause the caller to retry an already-created account.
        cancellationToken.ThrowIfCancellationRequested();

        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            RegistrationExpiresAtUtc = clock.GetUtcNow().AddDays(settings.Value.LifetimeDays)
        };

        IdentityResult result;
        try
        {
            result = await users.CreateAsync(user);
        }
        catch (DbUpdateException exception) when (IsDuplicateAccount(exception))
        {
            // A rejected insert must not remain queued in this scoped context.
            context.Entry(user).State = EntityState.Detached;
            return Result.Failure<RegisterUserResponse>(RegistrationErrors.AccountAlreadyExists);
        }

        if (result.Succeeded)
        {
            return Result.Success(new RegisterUserResponse(user.Id));
        }

        var failure = TranslateFailure(result);
        if (failure.Error != RegistrationErrors.AccountAlreadyExists)
            return failure;

        // Identity's duplicate checks can leave the stored user tracked in this scope.
        var existing = await users.FindByEmailAsync(email);
        var now = clock.GetUtcNow();
        if (existing is null || existing.EmailConfirmed || existing.PasswordHash is not null ||
            existing.RegistrationExpiresAtUtc is null || existing.RegistrationExpiresAtUtc > now)
            return failure;

        cancellationToken.ThrowIfCancellationRequested();
        IdentityResult? renewed = null;
        try
        {
            existing.RegistrationExpiresAtUtc = now.AddDays(settings.Value.LifetimeDays);
            renewed = await users.UpdateSecurityStampAsync(existing);
        }
        finally
        {
            if (renewed?.Succeeded != true)
                context.Entry(existing).State = EntityState.Detached;
        }

        if (renewed.Succeeded)
            return Result.Success(new RegisterUserResponse(existing.Id));

        return renewed.Errors.ToArray() is [{ Code: "ConcurrencyFailure" }]
            ? failure : Result.Failure<RegisterUserResponse>(RegistrationErrors.Failed);
    }

    private static bool IsDuplicateAccount(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "EmailIndex" or "UserNameIndex"
        };
    }

    private static Result<RegisterUserResponse> TranslateFailure(IdentityResult result)
    {
        var errors = result.Errors
            .Select(error => TranslateErrorCode(error.Code))
            .Distinct()
            .ToArray();

        // Only application-owned messages leave this adapter. Unknown failures take precedence;
        // ValidationResult accepts validation errors only, so conflicts cannot be mixed into it.
        if (errors.Length == 0 || errors.Contains(RegistrationErrors.Failed))
        {
            return Result.Failure<RegisterUserResponse>(RegistrationErrors.Failed);
        }

        var validationErrors = errors.Where(error => error.Type == ErrorType.Validation).ToArray();

        if (validationErrors.Length > 0)
        {
            return ValidationResult<RegisterUserResponse>.WithErrors(validationErrors);
        }

        return Result.Failure<RegisterUserResponse>(RegistrationErrors.AccountAlreadyExists);
    }

    private static Error TranslateErrorCode(string code) => code switch
    {
        "InvalidEmail" or "InvalidUserName" => RegistrationErrors.InvalidEmail,
        "DuplicateEmail" or "DuplicateUserName" => RegistrationErrors.AccountAlreadyExists,
        _ => RegistrationErrors.Failed
    };
}
