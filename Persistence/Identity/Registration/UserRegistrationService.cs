using Application.Abstractions.Email;
using Persistence.Email;
using Application.Abstractions.Identity;
using Application.Users.RegisterUser;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Persistence.Identity.Registration;

internal sealed class UserRegistrationService(UserManager<ApplicationUser> users, ApplicationDbContext context,
    TimeProvider clock, IOptions<RegistrationOptions> settings, IRecipientAvailability availability,
    IConfirmationEmailAdmission admission)
    : IUserRegistrationService
{
    public async Task<Result<RegisterUserResponse>> RegisterAsync(
        string email,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using var transaction = await admission.TryBeginAsync(cancellationToken);
            if (transaction is null)
            {
                ConfirmationEmailMetrics.RecordScheduling("register", "full");
                return Result.Failure<RegisterUserResponse>(ConfirmationEmailErrors.SchedulingUnavailable);
            }
            return await CreateOrRenewAsync(email, transaction, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            ConfirmationEmailMetrics.RecordScheduling("register", "failed");
            if (PostgreSqlErrors.IsUnavailable(error))
                return Result.Failure<RegisterUserResponse>(ConfirmationEmailErrors.SchedulingUnavailable);
            throw;
        }
    }

    private async Task<Result<RegisterUserResponse>> CreateOrRenewAsync(string email,
        IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        var blockedUntil = (await availability.RestrictionAsync(email, cancellationToken))?.Until;
        var now = clock.GetUtcNow();
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            RegistrationExpiresAtUtc = now.AddDays(settings.Value.LifetimeDays)
        };

        // The EF Identity store calls SaveChanges on this same scoped context. Stage the
        // dependent first so the FK-ordered user and job inserts share its atomic save.
        var job = StageJob(user, now, blockedUntil);
        IdentityResult? result = null;
        try
        {
            result = await users.CreateAsync(user);
        }
        catch (DbUpdateException exception) when (IsDuplicateAccount(exception))
        {
            return Result.Failure<RegisterUserResponse>(RegistrationErrors.AccountAlreadyExists);
        }
        finally
        {
            context.Entry(job).State = EntityState.Detached;
            if (result?.Succeeded != true)
                context.Entry(user).State = EntityState.Detached;
        }

        if (result.Succeeded)
        {
            await transaction.CommitAsync(cancellationToken);
            ConfirmationEmailMetrics.RecordScheduling("register", "scheduled");
            return Result.Success(new RegisterUserResponse(user.Id));
        }

        var failure = TranslateFailure(result);
        if (failure.Error != RegistrationErrors.AccountAlreadyExists)
            return failure;

        var existing = await users.FindByEmailAsync(email);
        now = clock.GetUtcNow();
        if (existing is null || existing.EmailConfirmed || existing.PasswordHash is not null ||
            existing.RegistrationExpiresAtUtc is null || existing.RegistrationExpiresAtUtc > now)
            return failure;

        // Identity's optimistic update locks this user before touching its jobs. Resend
        // follows the same lock order. A failed insert rolls back the stamp and expiry too.
        var committed = false;
        ConfirmationEmailJob? replacement = null;
        try
        {
            existing.RegistrationExpiresAtUtc = now.AddDays(settings.Value.LifetimeDays);
            var renewed = await users.UpdateSecurityStampAsync(existing);
            if (!renewed.Succeeded)
                return renewed.Errors.ToArray() is [{ Code: "ConcurrencyFailure" }]
                    ? failure : Result.Failure<RegisterUserResponse>(RegistrationErrors.Failed);

            await context.Set<ConfirmationEmailJob>()
                .Where(j => j.UserId == existing.Id && j.Purpose == EmailPurpose.Activation &&
                    (j.Status == ConfirmationEmailJobStatus.Pending || j.Status == ConfirmationEmailJobStatus.Processing))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(j => j.Status, ConfirmationEmailJobStatus.Cancelled)
                    .SetProperty(j => j.LockId, (Guid?)null)
                    .SetProperty(j => j.LockedUntilUtc, (DateTimeOffset?)null)
                    .SetProperty(j => j.CompletedAtUtc, now), cancellationToken);

            blockedUntil = (await availability.RestrictionAsync(existing.Email!, cancellationToken))?.Until;
            replacement = StageJob(existing, now, blockedUntil);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            committed = true;
            ConfirmationEmailMetrics.RecordScheduling("renew", "scheduled");
            return Result.Success(new RegisterUserResponse(existing.Id));
        }
        finally
        {
            if (replacement is not null)
                context.Entry(replacement).State = EntityState.Detached;
            if (!committed)
                context.Entry(existing).State = EntityState.Detached;
        }
    }

    private ConfirmationEmailJob StageJob(ApplicationUser user, DateTimeOffset now, DateTimeOffset? blockedUntil)
    {
        var next = blockedUntil > now ? blockedUntil.Value : now;
        var expiredBeforeSend = next >= user.RegistrationExpiresAtUtc;
        var job = new ConfirmationEmailJob
        {
            UserId = user.Id,
            ExpiresAtUtc = user.RegistrationExpiresAtUtc!.Value,
            CreatedAtUtc = now,
            NextAttemptAtUtc = next,
            Status = expiredBeforeSend ? ConfirmationEmailJobStatus.Cancelled : ConfirmationEmailJobStatus.Pending,
            CompletedAtUtc = expiredBeforeSend ? now : null
        };
        context.Add(job);
        return job;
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
