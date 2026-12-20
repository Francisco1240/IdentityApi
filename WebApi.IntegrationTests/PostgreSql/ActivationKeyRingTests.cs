using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using Serilog.Formatting.Compact;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class ActivationKeyRingTests(PostgreSqlFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ActivationAcrossRestartAndRotation_RequiresMatchingKeysAndPurpose_ConsumesBothLinks()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var connection = db.Database.GetConnectionString()!;
        var email = $"rotation-{Guid.NewGuid():N}@example.test";
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var directory = Directory.CreateTempSubdirectory("identity-activation-");
        var shared = directory.CreateSubdirectory("shared");
        var newOnly = directory.CreateSubdirectory("new-only");
        var empty = directory.CreateSubdirectory("empty");

        WebApplicationFactory<Program> Replica(PostgreSqlApiFactory source) =>
            source.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConfirmationEmailPolicy:RecipientHashKey"] = secret,
                    ["ConfirmationEmailPolicy:RecipientCooldown"] = "00:00:00.001"
                })));

        try
        {
            (Guid Id, string Code) original;
            Guid nextKey;
            await using (var issuer = new PostgreSqlApiFactory(connection, shared.FullName))
            {
                var first = Replica(issuer);
                original = await IssueAsync(first, email, "register");
                CheckDiagnostics(issuer, email, original.Id.ToString(), original.Code, secret);
                var manager = first.Services.GetRequiredService<IKeyManager>();
                var now = DateTimeOffset.UtcNow;
                nextKey = manager.CreateNewKey(now, now.AddDays(90)).KeyId;
            }

            // A new host reloads the ring. Isolate the successor key to prove the resend used it.
            var file = $"key-{nextKey:D}.xml";
            File.Copy(Path.Combine(shared.FullName, file), Path.Combine(newOnly.FullName, file));
            await using var restarted = new PostgreSqlApiFactory(connection, shared.FullName);
            var producer = Replica(restarted);
            var second = await IssueAsync(producer, email, "resend-confirmation");
            Assert.Equal(original.Id, second.Id);
            Assert.True(original.Code != second.Code);

            await using var isolated = new PostgreSqlApiFactory(connection, newOnly.FullName);
            await using var missing = new PostgreSqlApiFactory(connection, empty.FullName);
            var otherApp = restarted.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddDataProtection().SetApplicationName("IsolatedIdentity")));
            var before = await db.Users.AsNoTracking().SingleAsync(u => u.Id == original.Id, Token);
            const string invalid = "AccountActivation.InvalidLink";
            await ActivateAsync(missing, original, Password, invalid);
            await ActivateAsync(isolated, original, Password, invalid);
            await ActivateAsync(otherApp, original, Password, invalid);
            // A password error is only possible after the native token has been accepted.
            await ActivateAsync(isolated, second, "short", "Registration.PasswordTooShort");

            var pending = await db.Users.AsNoTracking().SingleAsync(u => u.Id == original.Id, Token);
            Assert.False(pending.EmailConfirmed);
            Assert.Null(pending.PasswordHash);
            Assert.Equal(before.RegistrationExpiresAtUtc, pending.RegistrationExpiresAtUtc);
            Assert.Equal(before.SecurityStamp, pending.SecurityStamp);
            Assert.Equal(before.ConcurrencyStamp, pending.ConcurrencyStamp);

            await using var consumer = new PostgreSqlApiFactory(connection, shared.FullName);
            await ActivateAsync(consumer, original, Password, null);
            var activated = await db.Users.AsNoTracking().SingleAsync(u => u.Id == original.Id, Token);
            Assert.True(activated.EmailConfirmed);
            Assert.NotNull(activated.PasswordHash);
            Assert.Null(activated.RegistrationExpiresAtUtc);
            Assert.NotEqual(before.SecurityStamp, activated.SecurityStamp);
            await ActivateAsync(producer, second, Password + "2", invalid);
            await ActivateAsync(consumer, original, Password + "3", invalid);
            var final = await db.Users.AsNoTracking().SingleAsync(u => u.Id == original.Id, Token);
            Assert.Equal(activated.ConcurrencyStamp, final.ConcurrencyStamp);
            Assert.True(activated.PasswordHash == final.PasswordHash);

            foreach (var host in new[] { restarted, missing, isolated, consumer })
                CheckDiagnostics(host, email, original.Id.ToString(), original.Code, second.Code,
                    Password, activated.PasswordHash, secret);
        }
        finally
        {
            directory.Delete(recursive: true);
            // Attempts outlive their jobs and would otherwise consume the shared fixture's budget.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "ConfirmationEmailAttempts" a USING "ConfirmationEmailJobs" j, "AspNetUsers" u
                WHERE a."JobId" = j."Id" AND j."UserId" = u."Id" AND u."Email" = {email}
                """, CancellationToken.None);
            await db.Users.Where(u => u.Email == email).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    private const string Password = "synthetic rotation password 71!";

    private static async Task<(Guid Id, string Code)> IssueAsync(WebApplicationFactory<Program> host,
        string email, string route)
    {
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using var response = await client.PostAsJsonAsync("/api/users/" + route, new { email }, Token);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        using var scope = host.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
        Assert.True(await processor.ProcessNextAsync(TimeSpan.FromSeconds(90), Token));
        var sender = Assert.IsType<RecordingEmailSender>(scope.ServiceProvider.GetRequiredService<IConfirmationEmailSender>());
        var message = Assert.Single(sender.Messages);
        Assert.True(message.Recipient == email);
        return (message.UserId, message.Code);
    }

    private static async Task ActivateAsync(WebApplicationFactory<Program> host, (Guid Id, string Code) link,
        string password, string? error)
    {
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using var response = await client.PostAsJsonAsync("/api/users/activate",
            new { userId = link.Id, code = link.Code, password }, Token);
        Assert.Equal(error is null ? HttpStatusCode.NoContent : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync(Token);
        Assert.True(error is null ? body.Length == 0 : body.Contains(error, StringComparison.Ordinal));
        Assert.False(body.Contains(link.Code) || body.Contains(password) || body.Contains(link.Id.ToString()));
    }

    private static void CheckDiagnostics(PostgreSqlApiFactory host, params string[] markers)
    {
        Assert.NotEmpty(host.Logs.Events);
        Assert.NotEmpty(host.Traces.Activities);
        using var output = new StringWriter();
        var formatter = new CompactJsonFormatter();
        foreach (var log in host.Logs.Events)
            formatter.Format(log, output);
        foreach (var span in host.Traces.Activities)
        {
            output.WriteLine($"{span.DisplayName} {span.StatusDescription} {string.Join(" ", span.TagObjects)}");
            foreach (var evt in span.Events)
                output.WriteLine($"{evt.Name} {string.Join(" ", evt.Tags)}");
        }
        var data = output.ToString();
        foreach (var marker in markers)
            Assert.False(data.Contains(marker, StringComparison.OrdinalIgnoreCase), "Sensitive activation diagnostics.");
    }
}
