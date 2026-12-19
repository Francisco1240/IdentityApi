using System.Diagnostics.Metrics;
using Application.Abstractions.Email;
using Domain.Shared;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Persistence.Identity;
using Npgsql;

namespace Persistence.Email;

internal sealed class ConfirmationEmailScheduler(ApplicationDbContext db, UserManager<ApplicationUser> users,
    IRecipientAvailability availability, IConfirmationEmailAdmission admission) : IConfirmationEmailScheduler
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
        try
        {
            await using var transaction = await admission.TryBeginAsync(cancellationToken);
            if (transaction is null)
            {
                Record("resend", "full");
                return Result.Failure(ConfirmationEmailErrors.SchedulingUnavailable);
            }
            // Serialize with authorization for this account. Read the history after the lock wait.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT 1 FROM "AspNetUsers" WHERE "NormalizedEmail" = {normalized} FOR UPDATE
                """, cancellationToken);
            var blocked = await availability.BlockedUntilAsync(email, cancellationToken) is not null;
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "ConfirmationEmailJobs"
                    ("Id", "UserId", "RegistrationExpiresAtUtc", "CreatedAtUtc", "NextAttemptAtUtc", "Status")
                SELECT {Guid.NewGuid()}, "Id", "RegistrationExpiresAtUtc", statement_timestamp(), statement_timestamp(), 0
                FROM "AspNetUsers"
                WHERE NOT {blocked} AND "NormalizedEmail" = {normalized}
                  AND NOT "EmailConfirmed" AND "PasswordHash" IS NULL
                  AND "Email" IS NOT NULL AND "RegistrationExpiresAtUtc" > statement_timestamp()
                ON CONFLICT ("UserId") WHERE "Status" IN (0, 1) DO NOTHING
                """, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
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
