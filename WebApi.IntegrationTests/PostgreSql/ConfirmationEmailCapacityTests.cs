using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Persistence;
using Persistence.Email;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ConfirmationEmailCapacityTests(PostgreSqlFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LastSlot_IsSharedByRegistrationRenewalAndResend_WithoutBlockingActivation()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var key = scope.ServiceProvider.GetRequiredService<IOptions<ConfirmationEmailPolicyOptions>>().Value.RecipientHashKey;
        await using var source = new PostgreSqlApiFactory(db.Database.GetConnectionString()!);
        WebApplicationFactory<Program> Replica() => source.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConfirmationEmailPolicy:RecipientHashKey"] = key,
                ["ConfirmationEmailPolicy:MaxActiveJobs"] = "1",
                ["RateLimiting:Register:PermitLimit"] = "20"
            })));
        await using var left = Replica();
        await using var right = Replica();
        using var a = left.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var b = right.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var owner = left.Services.CreateScope();
        var manager = owner.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var suffix = $"{Guid.NewGuid():N}@example.test";
        var fresh = "new-" + suffix;
        var live = "live-" + suffix;
        var expired = "expired-" + suffix;
        var missing = "missing-" + suffix;
        var emails = new[] { fresh, live, expired, missing };
        var account = new ApplicationUser { Email = live, UserName = live, RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) };
        var old = new ApplicationUser { Email = expired, UserName = expired, RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(-1) };

        async Task<bool> Submit(HttpClient client, string email, string route = "register")
        {
            using var response = await client.PostAsJsonAsync("/api/users/" + route, new { email }, Token);
            if (response.StatusCode == HttpStatusCode.NoContent)
                return true;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Null(response.Headers.RetryAfter);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var body = await response.Content.ReadAsStringAsync(Token);
            Assert.False(body.Contains(suffix, StringComparison.OrdinalIgnoreCase));
            using var problem = JsonDocument.Parse(body);
            Assert.Equal(ConfirmationEmailErrors.SchedulingUnavailable.Code, problem.RootElement.GetProperty("type").GetString());
            Assert.Equal(ConfirmationEmailErrors.SchedulingUnavailable.Message, problem.RootElement.GetProperty("detail").GetString());
            return false;
        }

        try
        {
            Assert.True((await manager.CreateAsync(account)).Succeeded);
            Assert.True((await manager.CreateAsync(old)).Succeeded);
            var code = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(await manager.GenerateUserTokenAsync(
                account, TokenOptions.DefaultProvider, "IdentityApi.AccountActivation.v1")));
            var results = await Task.WhenAll(Submit(a, fresh), Submit(b, expired), Submit(b, live, "resend-confirmation"));
            Assert.Single(results, accepted => accepted);
            Assert.Equal(results[0], await db.Users.AnyAsync(u => u.Email == fresh, Token));
            var saved = await db.Users.AsNoTracking().SingleAsync(u => u.Id == old.Id, Token);
            Assert.Equal(results[1], saved.SecurityStamp != old.SecurityStamp);
            Assert.Equal(results[1], saved.RegistrationExpiresAtUtc > DateTimeOffset.UtcNow);
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs" SET "Status" = 1, "LockId" = gen_random_uuid(),
                    "LockedUntilUtc" = now() + interval '1 minute' WHERE "Status" = 0
                    AND "UserId" IN (SELECT "Id" FROM "AspNetUsers" WHERE "Email" = ANY({emails}))
                """, Token));

            using var activation = await a.PostAsJsonAsync("/api/users/activate",
                new { userId = account.Id, code, password = "test activation during saturation" }, Token);
            Assert.Equal(HttpStatusCode.NoContent, activation.StatusCode);
            foreach (var address in emails)
            {
                Assert.False(await Submit(a, address));
                Assert.False(await Submit(b, address, "resend-confirmation"));
            }
            Assert.False(await db.Users.AnyAsync(u => u.Email == missing, Token));
            foreach (var path in new[] { "/health/live", "/health/ready" })
            {
                using var response = await b.GetAsync(path, Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "ConfirmationEmailJobs" SET "Status" = 4, "CompletedAtUtc" = now(),
                    "LockId" = NULL, "LockedUntilUtc" = NULL WHERE "Status" = 1
                    AND "UserId" IN (SELECT "Id" FROM "AspNetUsers" WHERE "Email" = ANY({emails}))
                """, Token));
            Assert.True(await Submit(b, missing));
            Assert.True(await db.Users.AnyAsync(u => u.Email == missing, Token));
        }
        finally
        {
            await db.Users.Where(u => emails.Contains(u.Email!)).ExecuteDeleteAsync(CancellationToken.None);
        }
    }
}
