using WebApi.IntegrationTests.PostgreSql.Email;
using System.Net;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using Persistence.Identity;
using WebApi.Authentication;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class OAuthCredentialTests(PostgreSqlFixture fixture) : OAuthTest(fixture)
{
    [Fact]
    public Task Recovery_RespectsPersistentAttemptHistoryAndLocalRequestLimit() => WithServerAsync(async (host, client) =>
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await AdministrationTests.CreateActiveAsync(scope.ServiceProvider, Email);
        var recipient = scope.ServiceProvider.GetRequiredService<RecipientKeyGenerator>().Generate(Email);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ConfirmationEmailAttempts" ("Id","JobId","Purpose","RecipientKey","StartedAtUtc","CompletedAtUtc","Outcome")
            SELECT gen_random_uuid(),gen_random_uuid(),1,{recipient},now()-interval '15 min',now()-interval '15 min',0
            FROM generate_series(1,3)
            """, Token);
        async Task Request()
        {
            var response = await Form(client, "forgot-password", ("email", Email.ToUpperInvariant()));
            Assert.Contains("If eligible", await response.Content.ReadAsStringAsync(Token));
        }
        await Request();
        var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
        Assert.False(await processor.ProcessNextAsync(EmailJobTestData.Lease, Token));
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "ConfirmationEmailAttempts" SET "StartedAtUtc" = now()-interval '1 hour',
                "CompletedAtUtc" = now()-interval '1 hour'
            """, Token);
        await Request();
        await Deliver(host, EmailPurpose.PasswordRecovery);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "ConfirmationEmailAttempts" SET "StartedAtUtc" = now()-interval '2 min',
                "CompletedAtUtc" = now()-interval '2 min' WHERE "StartedAtUtc" > now()-interval '1 min'
            """, Token);
        for (int i = 0; i < 3; i++) await Request();
        Assert.False(await processor.ProcessNextAsync(EmailJobTestData.Lease, Token));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Form(client, "forgot-password", ("email", Email))).StatusCode);
    });

    [Fact]
    public Task PasswordReset_OneWinner_RevokesCookieAndGrant_AndKeepsPrivateDataOutOfLogs() =>
        WithServerAsync(async (host, client) =>
        {
            using var setup = host.Services.CreateScope();
            var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
            var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var offline = await AuthorizePersonal(client);
            client.DefaultRequestHeaders.Authorization = null;
            foreach (var address in new[] { "unknown@example.test", Email, Email })
                Assert.Contains("If eligible", await (await Form(client, "forgot-password", ("email", address))).Content.ReadAsStringAsync(Token));
            var code = await Deliver(host, EmailPurpose.PasswordRecovery);
            Assert.NotEmpty(code);
            Assert.False(await setup.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>()
                .ProcessNextAsync(EmailJobTestData.Lease, Token));
            var csrf = await Field(await client.GetAsync("/account/reset-password", Token));
            var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(i =>
                Post(client, "/account/reset-password", new()
                {
                    ["ticket"] = code, ["next"] = NewPassword + i, ["__RequestVerificationToken"] = csrf
                })));
            var bodies = await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync(Token)));
            var winner = Array.FindIndex(bodies, b => b.Contains("Request processed"));
            Assert.Single(bodies, b => b.Contains("Request processed"));
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Token);
            Assert.True(await setup.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CheckPasswordAsync(user, NewPassword + winner));
            Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/account", Token)).StatusCode);
            Assert.False((await Refresh(client, offline)).IsSuccessStatusCode);
            Api.CheckDiagnostics(code, Email, Password, NewPassword, offline.GetProperty("refresh_token").GetString()!);
        });

    [Fact]
    public Task EmailChange_ReplacementInvalidatesOldTicket_AndPasswordChangeCancelsOutstandingRequest() =>
        WithServerAsync(async (host, client) =>
        {
            using var setup = host.Services.CreateScope();
            await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
            await Login(client);
            async Task<string> Request(string address)
            {
                var response = await Form(client, "change-email", ("password", Password), ("email", address));
                Assert.Contains("Request processed", await response.Content.ReadAsStringAsync(Token));
                return await Deliver(host, EmailPurpose.ConfirmEmailChange);
            }
            var first = await Request("first@example.test");
            var second = await Request("second@example.test");
            Assert.Contains("could not", await (await Form(client, "confirm-email-change", ("ticket", first))).Content.ReadAsStringAsync(Token));
            Assert.Equal(HttpStatusCode.Redirect,
                (await Form(client, "change-password", ("password", Password), ("next", NewPassword))).StatusCode);
            Assert.Contains("could not", await (await Form(client, "confirm-email-change", ("ticket", second))).Content.ReadAsStringAsync(Token));
            var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(Email, (await db.Users.AsNoTracking().SingleAsync(Token)).Email);
            Assert.True(await db.Set<UserSession>().AllAsync(s => s.RevokedAtUtc != null, Token));
        });

    [Fact]
    public Task Root_RequiresBothMailboxesAndMfa_CannotDisableFactor() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var key = await EnableAsync(setup.ServiceProvider, id);
        await Provisioning.RootAsync(setup.ServiceProvider, id, Token);
        await LoginMfa(client, key);
        var denied = await Form(client, "mfa/disable", ("password", Password), ("code", AuthenticatorCode(key, 1)));
        Assert.Contains("Verification failed", await denied.Content.ReadAsStringAsync(Token));
        const string address = "new-root@example.test";
        var request = await Form(client, "change-email", ("password", Password), ("factor", AuthenticatorCode(key, 2)), ("email", address));
        Assert.Contains("Request processed", await request.Content.ReadAsStringAsync(Token));
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var send = host.Services.CreateScope();
        var processor = send.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
        for (var i = 0; i < 2; i++) Assert.True(await processor.ProcessNextAsync(EmailJobTestData.Lease, Token));
        var messages = EmailJobTestData.Sender(send).Messages;
        var next = messages.Single(m => m.Recipient == address).Code;
        var previous = messages.Single(m => m.Recipient == Email).Code;
        async Task<string> Confirm(string ticket) =>
            await (await Form(client, "confirm-email-change", ("ticket", ticket))).Content.ReadAsStringAsync(Token);
        Assert.Contains("Request processed", await Confirm(next));
        Assert.Contains("could not", await Confirm(next));
        Assert.Equal(Email, (await db.Users.AsNoTracking().SingleAsync(Token)).Email);
        Assert.Contains("Request processed", await Confirm(previous));
        var user = await db.Users.AsNoTracking().SingleAsync(Token);
        Assert.Equal(address, user.Email);
        Assert.Equal(address, user.UserName);
        Assert.Equal(address.ToUpperInvariant(), user.NormalizedUserName);
        Assert.True(user.TwoFactorEnabled && user.EmailConfirmed);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/account", Token)).StatusCode);
    });

    [Fact]
    public Task CredentialAuditFailure_RollsBackPasswordCookieAndOfflineGrant() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var initial = await db.Users.AsNoTracking().SingleAsync(Token);
        var offline = await AuthorizePersonal(client);
        client.DefaultRequestHeaders.Authorization = null;
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "SecurityAuditEvents" ADD CONSTRAINT fail_notice CHECK ("PendingNotification" IS NULL) NOT VALID
            """, Token);
        try
        {
            var failed = await Form(client, "change-password", ("password", Password), ("next", NewPassword));
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            var current = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Token);
            Assert.Equal(initial.PasswordHash, current.PasswordHash);
            Assert.Equal(initial.SecurityStamp, current.SecurityStamp);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/account", Token)).StatusCode);
            Assert.True((await Refresh(client, offline)).IsSuccessStatusCode);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(
                """ALTER TABLE "SecurityAuditEvents" DROP CONSTRAINT fail_notice""", CancellationToken.None);
        }
    });
}
