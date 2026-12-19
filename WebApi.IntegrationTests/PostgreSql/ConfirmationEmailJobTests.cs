using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Application.Users.ResendEmailConfirmation;
using Mediator;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailJobTests(PostgreSqlFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedJob_RollsBackUserAndPriorJobWithoutLeakingProviderDetails(bool renew)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var registration = scope.ServiceProvider.GetRequiredService<IUserRegistrationService>();
        var email = $"rollback-{Guid.NewGuid():N}@example.test";
        ApplicationUser? before = null;
        if (renew)
        {
            var first = await registration.RegisterAsync(email, Cancellation);
            Assert.True(first.IsSuccess);
            await db.Users.Where(u => u.Id == first.Value.UserId).ExecuteUpdateAsync(update =>
                update.SetProperty(u => u.RegistrationExpiresAtUtc, DateTimeOffset.UtcNow.AddHours(-1)), Cancellation);
            db.ChangeTracker.Clear();
            before = await db.Users.AsNoTracking().SingleAsync(u => u.Email == email, Cancellation);
        }

        // A failure after the INSERT must also roll back any preceding Identity writes.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_activation_job() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'private-job-failure %', NEW."UserId";
            END; $$;
            CREATE TRIGGER reject_activation_job AFTER INSERT ON "ConfirmationEmailJobs"
            FOR EACH ROW EXECUTE FUNCTION reject_activation_job();
            """, Cancellation);
        try
        {
            await Assert.ThrowsAsync<DbUpdateException>(() => registration.RegisterAsync(email, Cancellation));
            Assert.False(db.ChangeTracker.HasChanges());
            Assert.Equal(0, await db.SaveChangesAsync(Cancellation));
            using var readScope = fixture.Services.CreateScope();
            var read = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var after = await read.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Email == email, Cancellation);
            if (before is null)
            {
                Assert.Null(after);
            }
            else
            {
                Assert.NotNull(after);
                Assert.Equal(before.RegistrationExpiresAtUtc, after.RegistrationExpiresAtUtc);
                Assert.Equal(before.SecurityStamp, after.SecurityStamp);
                Assert.Equal(before.ConcurrencyStamp, after.ConcurrencyStamp);
                Assert.Equal(new short[] { 0 }, await StatesAsync(read, before.Id));
            }

            using var output = new StringWriter();
            var formatter = new CompactJsonFormatter();
            foreach (var entry in fixture.Logs.Events)
                formatter.Format(entry, output);
            var logs = output.ToString();
            Assert.False(logs.Contains("private-job-failure", StringComparison.Ordinal));
            Assert.False(logs.Contains(email, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER reject_activation_job ON "ConfirmationEmailJobs";
                DROP FUNCTION reject_activation_job();
                """, CancellationToken.None);
            await db.Users.Where(u => u.Email == email).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ConcurrentResends_OnlyScheduleOneActiveJobAndPreserveTerminalHistory()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var email = $"resend-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser
        {
            Email = email, UserName = email, RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1)
        };
        Assert.True((await manager.CreateAsync(user)).Succeeded);

        async Task ResendAsync()
        {
            using var request = fixture.Services.CreateScope();
            var result = await request.ServiceProvider.GetRequiredService<ISender>().Send(
                new ResendEmailConfirmationCommand($" {email.ToUpperInvariant()} "), Cancellation);
            Assert.True(result.IsSuccess);
            var sender = request.ServiceProvider.GetRequiredService<IConfirmationEmailSender>();
            Assert.Empty(Assert.IsType<RecordingEmailSender>(sender).Messages);
        }

        try
        {
            await Task.WhenAll(ResendAsync(), ResendAsync(), ResendAsync());
            Assert.Equal(new short[] { 0 }, await StatesAsync(db, user.Id));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs" SET "Status" = 1, "LockId" = gen_random_uuid(), "LockedUntilUtc" = now() WHERE "UserId" = {user.Id}
                """, Cancellation);
            await ResendAsync();
            Assert.Equal(new short[] { 1 }, await StatesAsync(db, user.Id));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs" SET "Status" = 2, "LockId" = NULL, "LockedUntilUtc" = NULL, "CompletedAtUtc" = now()
                WHERE "UserId" = {user.Id}
                """, Cancellation);
            await ResendAsync();
            Assert.Equal(new short[] { 0, 2 }, await StatesAsync(db, user.Id));
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id, Cancellation);
            Assert.Equal(user.SecurityStamp, saved.SecurityStamp);
            Assert.Equal(user.ConcurrencyStamp, saved.ConcurrencyStamp);
        }
        finally
        {
            await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(CancellationToken.None);
        }
        Assert.Empty(await StatesAsync(db, user.Id));
    }

    private static Task<short[]> StatesAsync(ApplicationDbContext db, Guid userId) =>
        db.Database.SqlQuery<short>($"""
            SELECT "Status" AS "Value" FROM "ConfirmationEmailJobs"
            WHERE "UserId" = {userId} ORDER BY "Status"
            """).ToArrayAsync(Cancellation);
}
