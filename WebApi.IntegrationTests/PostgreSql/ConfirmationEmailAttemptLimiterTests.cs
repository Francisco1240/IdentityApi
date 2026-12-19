using System.Net;
using System.Net.Http.Json;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Persistence;
using Persistence.Email;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailAttemptLimiterTests(PostgreSqlFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);

    private static WebApplicationFactory<Program> Replica(PostgreSqlApiFactory source, string secret, int limit) =>
        source.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConfirmationEmailPolicy:RecipientHashKey"] = secret,
                ["ConfirmationEmailPolicy:GlobalMinuteLimit"] = limit.ToString(),
                ["ConfirmationEmailPolicy:GlobalHourlyLimit"] = limit.ToString(),
                ["ConfirmationEmailPolicy:GlobalDailyLimit"] = limit.ToString()
            })));

    [Fact]
    public async Task TwoHosts_OnlyOneCanConsumeTheLastGlobalSlot()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var previous = await db.Database.SqlQueryRaw<int>("""
            SELECT count(*)::int AS "Value" FROM "ConfirmationEmailAttempts"
            WHERE "StartedAtUtc" > now() - interval '24 hours'
            """).SingleAsync(Token);
        var secret = scope.ServiceProvider.GetRequiredService<IOptions<ConfirmationEmailPolicyOptions>>().Value.RecipientHashKey;
        await using var source = new PostgreSqlApiFactory(db.Database.GetConnectionString()!);
        await using var first = Replica(source, secret, previous + 1);
        await using var second = Replica(source, secret, previous + 1);
        using var left = first.Services.CreateScope();
        using var right = second.Services.CreateScope();
        var emails = new[] { $"left-{Guid.NewGuid():N}@example.test", $"right-{Guid.NewGuid():N}@example.test" };
        try
        {
            var registration = scope.ServiceProvider.GetRequiredService<IUserRegistrationService>();
            foreach (var email in emails)
                Assert.True((await registration.RegisterAsync(email, Token)).IsSuccess);

            var workers = new[] { left.ServiceProvider, right.ServiceProvider };
            var processed = await Task.WhenAll(workers.Select(services =>
                services.GetRequiredService<ConfirmationEmailJobProcessor>().ProcessNextAsync(Lease, Token)));
            Assert.All(processed, value => Assert.True(value));
            Assert.Equal(1, workers.Sum(services => Assert.IsType<RecordingEmailSender>(
                services.GetRequiredService<IConfirmationEmailSender>()).Messages.Count));
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT (count(*) FILTER (WHERE j."Status" = 2 AND j."AttemptCount" = 1 AND a."Outcome" = 1) = 1
                    AND count(*) FILTER (WHERE j."Status" = 0 AND j."AttemptCount" = 0 AND a."Id" IS NULL
                        AND j."LockId" IS NULL AND j."LockedUntilUtc" IS NULL AND j."NextAttemptAtUtc" > now()) = 1) AS "Value"
                FROM "ConfirmationEmailJobs" j JOIN "AspNetUsers" u ON u."Id" = j."UserId"
                LEFT JOIN "ConfirmationEmailAttempts" a ON a."JobId" = j."Id"
                WHERE u."Email" = ANY({emails})
                """).SingleAsync(Token));
        }
        finally
        {
            await db.Users.Where(u => emails.Contains(u.Email!)).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(5, 10, 50)]
    [InlineData(10, 120, 1320)]
    [InlineData(1, 2, 3)]
    public async Task RollingLimits_UsePersistedStartsAndUnknownCompletion(int count, int ageMinutes, int delayMinutes)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var email = $"window-{Guid.NewGuid():N}@example.test";
        var key = scope.ServiceProvider.GetRequiredService<RecipientKeyGenerator>().Generate(email);
        var availability = scope.ServiceProvider.GetRequiredService<IRecipientAvailability>();
        try
        {
            var start = await db.Database.SqlQuery<DateTimeOffset>($"""
                SELECT now() - {TimeSpan.FromMinutes(ageMinutes)} AS "Value"
                """).SingleAsync(Token);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "ConfirmationEmailAttempts" ("Id","JobId","RecipientKey","StartedAtUtc","CompletedAtUtc","Outcome")
                SELECT gen_random_uuid(),gen_random_uuid(),{key},{start},
                    CASE WHEN {count} < 10 THEN {start} END,
                    CASE WHEN {count} = 1 THEN 0 WHEN {count} = 5 THEN 1 END
                FROM generate_series(1,{count})
                """, Token);
            var restriction = await availability.RestrictionAsync(email.ToUpperInvariant(), Token);
            Assert.NotNull(restriction);
            Assert.Equal(start.AddMinutes(ageMinutes + delayMinutes), restriction.Until);
            Assert.Equal(count > 1, restriction.Quota);
            if (count == 10)
            {
                // The daily quota survives recovery, including the original rolling deadline.
                var cleanup = scope.ServiceProvider.GetRequiredService<ConfirmationEmailCleanup>();
                Assert.Equal(count, await cleanup.ResolveAbandonedAttemptsAsync(Token));
                Assert.Equal(restriction, await availability.RestrictionAsync(email, Token));
            }
            using var metrics = new ActivationMeasurements();
            var scheduler = scope.ServiceProvider.GetRequiredService<IConfirmationEmailScheduler>();
            Assert.True((await scheduler.ScheduleResendAsync(email, Token)).IsSuccess);
            var reason = count > 1 ? "suppressed_quota" : "suppressed_cooldown";
            Assert.Equal(1, metrics.Sum("scheduling", $"operation=resend,outcome={reason}"));
            Assert.Equal(0, metrics.Sum("attempts"));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailAttempts"
                SET "StartedAtUtc" = "StartedAtUtc" - interval '25 hours',
                    "CompletedAtUtc" = "CompletedAtUtc" - interval '25 hours'
                WHERE "RecipientKey" = {key}
                """, Token);
            Assert.Null(await availability.RestrictionAsync(email, Token));
        }
        finally
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "ConfirmationEmailAttempts" WHERE "RecipientKey" = {key}
                """, CancellationToken.None);
        }
    }

    [Fact]
    public async Task CooldownSurvivesDeletionAndRestart_ResendReturnsUniformNoContent()
    {
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var email = $"restart-{Guid.NewGuid():N}@example.test";
        var secret = services.GetRequiredService<IOptions<ConfirmationEmailPolicyOptions>>().Value.RecipientHashKey;
        try
        {
            var created = await services.GetRequiredService<IUserRegistrationService>().RegisterAsync(email, Token);
            Assert.True(await services.GetRequiredService<ConfirmationEmailJobProcessor>().ProcessNextAsync(Lease, Token));
            await using var source = new PostgreSqlApiFactory(db.Database.GetConnectionString()!);
            await using var restarted = Replica(source, secret, 1000);
            using var client = restarted.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
            foreach (var address in new[] { email.ToUpperInvariant(), "missing@example.test" })
            {
                using var response = await client.PostAsJsonAsync("/api/users/resend-confirmation", new { email = address }, Token);
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                Assert.Empty(await response.Content.ReadAsByteArrayAsync(Token));
                Assert.True(response.Headers.CacheControl?.NoStore);
                Assert.Null(response.Headers.RetryAfter);
            }
            Assert.Equal(1, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM "ConfirmationEmailJobs" WHERE "UserId" = {created.Value.UserId}
                """).SingleAsync(Token));
            await db.Users.Where(u => u.Id == created.Value.UserId).ExecuteDeleteAsync(Token);
            using var response2 = await client.PostAsJsonAsync("/api/users/register", new { email }, Token);
            Assert.Equal(HttpStatusCode.NoContent, response2.StatusCode);
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT (j."UserId" <> {created.Value.UserId} AND j."Status" = 0 AND j."AttemptCount" = 0
                    AND j."NextAttemptAtUtc" > now()) AS "Value"
                FROM "ConfirmationEmailJobs" j JOIN "AspNetUsers" u ON u."Id" = j."UserId"
                WHERE u."Email" = {email}
                """).SingleAsync(Token));
        }
        finally
        {
            await db.Users.Where(u => u.Email == email).ExecuteDeleteAsync(CancellationToken.None);
        }
    }
}
