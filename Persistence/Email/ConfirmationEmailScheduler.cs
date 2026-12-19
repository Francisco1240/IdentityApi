using System.Diagnostics.Metrics;
using Application.Abstractions.Email;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Persistence.Identity;
using Npgsql;

namespace Persistence.Email;

internal sealed class ConfirmationEmailScheduler(ApplicationDbContext db, UserManager<ApplicationUser> users,
    TimeProvider clock) : IConfirmationEmailScheduler
{
    private static readonly Meter Meter = new("IdentityApi.Activation");
    private static readonly Counter<long> Requests = Meter.CreateCounter<long>("identity.activation.scheduling");

    internal static void Record(string operation, string outcome) =>
        Requests.Add(1, new("operation", operation), new("outcome", outcome));

    internal static bool IsUnavailable(Exception error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is NpgsqlException { IsTransient: true })
                return true;
        }
        return false;
    }

    public async Task<Result> ScheduleResendAsync(string email, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = users.NormalizeEmail(email);
        var now = clock.GetUtcNow();
        try
        {
            // Lock and recheck the persisted registration in the same statement as the insert.
            // The partial unique index arbitrates concurrent requests without aborting the transaction.
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH eligible AS (
                    SELECT "Id", "RegistrationExpiresAtUtc"
                    FROM "AspNetUsers"
                    WHERE "NormalizedEmail" = {normalized}
                      AND NOT "EmailConfirmed" AND "PasswordHash" IS NULL
                      AND "Email" IS NOT NULL AND "RegistrationExpiresAtUtc" > {now}
                    FOR UPDATE
                )
                INSERT INTO "ConfirmationEmailJobs"
                    ("Id", "UserId", "RegistrationExpiresAtUtc", "CreatedAtUtc", "NextAttemptAtUtc", "Status")
                SELECT {Guid.NewGuid()}, "Id", "RegistrationExpiresAtUtc", {now}, {now}, 0 FROM eligible
                ON CONFLICT ("UserId") WHERE "Status" IN (0, 1) DO NOTHING
                """, cancellationToken);
            Record("resend", inserted == 1 ? "scheduled" : "unchanged");
            return Result.Success();
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            Record("resend", "failed");
            if (IsUnavailable(error))
                return Result.Failure(ConfirmationEmailErrors.SchedulingUnavailable);
            throw;
        }
    }
}
