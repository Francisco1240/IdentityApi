using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using Persistence.Identity;
using WebApi.Authentication;

namespace WebApi.IntegrationTests.PostgreSql;

public sealed partial class OAuthTests
{
    private const string Password = "Synthetic test password 42";
    private const string NewPassword = "A different synthetic password 45";
    private const string Personal = "openid offline_access identity.account.read identity.sessions.read identity.sessions.manage";

    private static async Task<HttpResponseMessage> Form(HttpClient client, string operation,
        params (string Key, string Value)[] fields)
    {
        var path = "/account/" + operation;
        var page = await client.GetAsync(path, Token);
        Assert.True(page.Headers.CacheControl?.NoStore);
        var values = fields.ToDictionary(x => x.Key, x => x.Value);
        values["__RequestVerificationToken"] = await Field(page);
        return await Post(client, path, values);
    }

    private static async Task<string> Deliver(WebApplicationFactory<Program> host, EmailPurpose purpose)
    {
        using var scope = host.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
        Assert.True(await processor.ProcessNextAsync(EmailJobTestData.Lease, Token));
        var sender = EmailJobTestData.Sender(scope);
        Assert.Equal(purpose, Assert.Single(sender.Purposes));
        return Assert.Single(sender.Messages).Code;
    }

    private static string InvalidCode(string key)
    {
        var valid = Enumerable.Range(-3, 7).Select(i => AuthenticatorCode(key, i)).ToHashSet();
        return Enumerable.Range(0, 8).Select(i => i.ToString("D6")).First(c => !valid.Contains(c));
    }

    private static async Task<string> EnableAsync(IServiceProvider services, Guid id)
    {
        var manager = services.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await manager.FindByIdAsync(id.ToString()))!;
        Assert.True((await manager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        Assert.True((await manager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        return (await manager.GetAuthenticatorKeyAsync(user))!;
    }

    // Use increasing steps within each flow so crossing a 30s boundary cannot repeat a code.
    private static async Task LoginMfa(HttpClient client, string key, int offset = 0)
    {
        var page = await Login(client);
        Assert.Equal(HttpStatusCode.Redirect, (await Post(client, "/account/login", new()
        {
            ["code"] = AuthenticatorCode(key, offset), ["__RequestVerificationToken"] = await Field(page)
        })).StatusCode);
    }

    [Fact]
    public Task Totp_ConcurrentSessions_OnlyOneCanConsumeTheSameCode() => WithServerAsync(async (host, first) =>
    {
        using var setup = host.Services.CreateScope();
        var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var key = await EnableAsync(setup.ServiceProvider, id);
        await using var replica = host.WithWebHostBuilder(_ => { });
        using var second = replica.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var a = await Field(await Login(first));
        var b = await Field(await Login(second));
        var code = AuthenticatorCode(key);
        Task<HttpResponseMessage> Verify(HttpClient client, string csrf) =>
            Post(client, "/account/login", new() { ["code"] = code, ["__RequestVerificationToken"] = csrf });
        var results = await Task.WhenAll(Verify(first, a), Verify(second, b));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.Redirect);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        using var read = host.Services.CreateScope();
        var record = await read.ServiceProvider.GetRequiredService<ApplicationDbContext>().UserTokens
            .SingleAsync(t => t.UserId == id && t.Name == "TotpUses", Token);
        Assert.DoesNotContain(code, record.Value!);
        var signedIn = results[0].StatusCode == HttpStatusCode.Redirect ? first : second;
        var replay = await Form(signedIn, "mfa/recovery-codes", ("password", Password), ("code", code));
        Assert.Contains("Verification failed", await replay.Content.ReadAsStringAsync(Token));
    });

    private static async Task<JsonElement> AuthorizePersonal(HttpClient client)
    {
        var result = await Json(await Post(client, "/connect/token", await Code(client, "portal", Personal, true)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.GetProperty("access_token").GetString());
        return result;
    }

    private static Task<HttpResponseMessage> Refresh(HttpClient client, JsonElement result) =>
        Post(client, "/connect/token", new() { ["client_id"] = "portal", ["grant_type"] = "refresh_token",
            ["refresh_token"] = result.GetProperty("refresh_token").GetString()! });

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
    public Task RemoteRevocation_ExpiredCookieWithOfflineGrant_IsListedAndRevokedIndependently() =>
        WithServerAsync(async (host, client) =>
        {
            using var setup = host.Services.CreateScope();
            var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
            var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            using var device = host.CreateClient(new WebApplicationFactoryClientOptions
                { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            var offline = await AuthorizePersonal(device);
            device.DefaultRequestHeaders.Authorization = null;
            var old = await db.Set<UserSession>().SingleAsync(Token);
            await db.Set<UserSession>().ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAtUtc,
                DateTimeOffset.UtcNow.AddMinutes(-1)), Token);
            Assert.Equal(HttpStatusCode.Redirect, (await device.GetAsync("/account", Token)).StatusCode);
            var renewed = await Json(await Refresh(device, offline));
            await AuthorizePersonal(client);
            const string account = "/api/account";
            Assert.Equal(id, (await Json(await client.GetAsync(account, Token))).GetProperty("id").GetGuid());
            var sessions = await Json(await client.GetAsync(account + "/sessions", Token));
            Assert.Equal(2, sessions.GetArrayLength());
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(account + "/sessions/" + old.Id, Token)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(device, renewed)).StatusCode);
            Assert.Single((await Json(await client.GetAsync(account + "/sessions", Token))).EnumerateArray());
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(account + "/sessions", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(account, Token)).StatusCode);
        });

    [Fact]
    public Task SessionWrite_RechecksRevokedAccessTokenAfterRowLock() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        await AuthorizePersonal(client);
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(Token);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT 1 FROM "AspNetUsers" WHERE "Id" = {id} FOR UPDATE
            """, Token);
        var pending = client.DeleteAsync("/api/account/sessions", Token);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(Token);
        wait.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await db.Database.SqlQueryRaw<bool>("""
            SELECT EXISTS (SELECT FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
            """).SingleAsync(wait.Token))
            Assert.False(pending.IsCompleted);
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "OpenIddictTokens" SET "Status" = 'revoked'
            WHERE "Subject" = {id.ToString()} AND "Type" = {OpenIddict.Abstractions.OpenIddictConstants.TokenTypeIdentifiers.AccessToken}
                AND "Status" = 'valid'
            """, Token));
        await tx.CommitAsync(Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await pending).StatusCode);
        Assert.Null((await db.Set<UserSession>().SingleAsync(Token)).RevokedAtUtc);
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
    public Task RecoveryCode_RestrictedSingleUse_AndPasswordResetCannotBypassMfa() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var key = await EnableAsync(setup.ServiceProvider, id);
        await LoginMfa(client, key);
        var codes = await Form(client, "mfa/recovery-codes", ("password", Password), ("code", AuthenticatorCode(key, 1)));
        var values = Regex.Matches(await codes.Content.ReadAsStringAsync(Token), "<code>([^<]+)").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(10, values.Length);
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var stored = await db.UserTokens.AsNoTracking().Where(t => t.UserId == id).ToListAsync(Token);
        Assert.DoesNotContain(stored, t => t.Value!.Contains(values[0]));
        await Form(client, "forgot-password", ("email", Email));
        var reset = await Deliver(host, EmailPurpose.PasswordRecovery);
        Assert.Contains("could not", await (await Form(client, "reset-password", ("ticket", reset), ("next", NewPassword)))
            .Content.ReadAsStringAsync(Token));
        Task<HttpResponseMessage> Start() => Form(client, "mfa/recover", ("email", Email), ("password", Password), ("backup", values[0]));
        var challenge = await Start();
        var replacement = Regex.Match(await challenge.Content.ReadAsStringAsync(Token), "<code>([^<]+)").Groups[1].Value;
        Assert.NotEmpty(replacement);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/account", Token)).StatusCode);
        Assert.Contains("Verification failed", await (await Start()).Content.ReadAsStringAsync(Token));
        var retry = await Form(client, "mfa/recover", ("code", InvalidCode(replacement)));
        var html = await retry.Content.ReadAsStringAsync(Token);
        Assert.Contains("Verification failed", html);
        Assert.DoesNotContain(replacement, html);
        Assert.Contains("name=\"code\"", html);
        var complete = await Post(client, "/account/mfa/recover", new()
        {
            ["__RequestVerificationToken"] = await Field(retry), ["code"] = AuthenticatorCode(replacement)
        });
        Assert.Equal(HttpStatusCode.Redirect, complete.StatusCode);
        await LoginMfa(client, replacement, 1);
        using var read = host.Services.CreateScope();
        var manager = read.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.Equal(0, await manager.CountRecoveryCodesAsync((await manager.FindByIdAsync(id.ToString()))!));
        Api.CheckDiagnostics(replacement, values[0], reset, Password, Email);
    });

    [Fact]
    public Task Suspension_RacesRefresh_AndNoticesSurviveSaturationAndReactivation() =>
        WithServerAsync(async (host, client) =>
        {
            using var setup = host.Services.CreateScope();
            var services = setup.ServiceProvider;
            var root = await AdministrationTests.CreateActiveAsync(services, Email);
            var key = await EnableAsync(services, root);
            await Provisioning.RootAsync(services, root, Token);
            await LoginMfa(client, key);
            var code = await Code(client, "admin",
                "openid identity.users.suspend identity.users.unlock identity.users.sessions.revoke");
            code["client_secret"] = secret;
            var payload = await Json(await Post(client, "/connect/token", code));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.GetProperty("access_token").GetString());
            const string target = "account@example.test";
            var id = await AdministrationTests.CreateActiveAsync(services, target);
            using var other = host.CreateClient(new WebApplicationFactoryClientOptions
                { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            await Login(other, target);
            var refresh = await Json(await Post(other, "/connect/token", await Code(other, "portal", Personal)));
            var db = services.GetRequiredService<ApplicationDbContext>();
            Assert.True((await services.GetRequiredService<IUserRegistrationService>().RegisterAsync("queued@example.test", Token)).IsSuccess);
            var path = $"/api/admin/users/{id}";
            Assert.Equal(HttpStatusCode.Forbidden,
                (await client.PutAsync($"/api/admin/users/{root}/suspension", null, Token)).StatusCode);
            var race = await Task.WhenAll(client.PutAsync(path + "/suspension", null, Token), Refresh(other, refresh));
            Assert.Equal(HttpStatusCode.NoContent, race[0].StatusCode);
            if (race[1].IsSuccessStatusCode)
                Assert.False((await Refresh(other, await Json(race[1]))).IsSuccessStatusCode);
            else Assert.Equal(HttpStatusCode.BadRequest, race[1].StatusCode);
            Assert.False(await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT FROM "OpenIddictTokens" WHERE "Subject" = {id.ToString()} AND "Status" = 'valid') AS "Value"
                """).SingleAsync(Token));
            Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync("/account", Token)).StatusCode);
            var notices = db.Set<SecurityAuditEvent>().Where(e => e.UserId == id && e.PendingNotification != null);
            var mail = services.GetRequiredService<SecurityMail>();
            await mail.PromoteAsync(Token);
            Assert.Equal(1, await notices.CountAsync(Token));
            await db.Users.Where(u => u.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.LockoutEnd, DateTimeOffset.UtcNow.AddMinutes(5)).SetProperty(x => x.AccessFailedCount, 3), Token);
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync(path + "/unlock", null, Token)).StatusCode);
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == id, Token);
            Assert.NotNull(user.SuspendedAtUtc);
            Assert.Null(user.LockoutEnd);
            Assert.Equal(0, user.AccessFailedCount);
            Assert.Equal(HttpStatusCode.OK, (await Login(other, target)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path + "/suspension", Token)).StatusCode);
            Assert.False((await Refresh(other, refresh)).IsSuccessStatusCode);
            Assert.Equal(HttpStatusCode.Redirect, (await Login(other, target)).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path + "/sessions", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync("/account", Token)).StatusCode);
            Assert.Equal(3, await notices.CountAsync(Token));
            await Deliver(host, EmailPurpose.Activation);
            using var worker = host.Services.CreateScope();
            await Task.WhenAll(mail.PromoteAsync(Token), worker.ServiceProvider.GetRequiredService<SecurityMail>().PromoteAsync(Token));
            Assert.Equal(2, await notices.CountAsync(Token));
            Assert.Empty(await Deliver(host, EmailPurpose.AccountSuspended));
        }, capacity: 1);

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
    [Fact]
    public Task ReplaceAuthenticator_RollsBackInvalidProof_ThenDisablesOnlyWithNewFactor() =>
        WithServerAsync(async (host, client) =>
        {
            using var setup = host.Services.CreateScope();
            var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
            var old = await EnableAsync(setup.ServiceProvider, id);
            await LoginMfa(client, old);
            var begin = await Form(client, "mfa/replace", ("password", Password), ("code", AuthenticatorCode(old, 1)));
            var key = Regex.Match(await begin.Content.ReadAsStringAsync(Token), "<code>([^<]+)").Groups[1].Value;
            Assert.NotEmpty(key);
            var proof = await Field(begin, "proof");
            var invalid = await Form(client, "mfa/replace", ("proof", proof), ("code", InvalidCode(key)));
            Assert.Contains("Verification failed", await invalid.Content.ReadAsStringAsync(Token));
            using var read = host.Services.CreateScope();
            var manager = read.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.Equal(old, await manager.GetAuthenticatorKeyAsync((await manager.FindByIdAsync(id.ToString()))!));
            Assert.Equal(HttpStatusCode.Redirect, (await Form(client, "mfa/replace", ("proof", proof),
                ("code", AuthenticatorCode(key, -1)))).StatusCode);
            await LoginMfa(client, key);
            Assert.Equal(HttpStatusCode.Redirect, (await Form(client, "mfa/disable", ("password", Password),
                ("code", AuthenticatorCode(key, 1)))).StatusCode);
            Assert.Equal(HttpStatusCode.Redirect, (await Login(client)).StatusCode);
        });

    [Fact]
    public Task RevokedRecoveryProof_CannotReplaceTheLiveFactor() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var key = await EnableAsync(setup.ServiceProvider, id);
        var manager = setup.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await manager.FindByIdAsync(id.ToString()))!;
        var backup = Assert.Single((await manager.GenerateNewTwoFactorRecoveryCodesAsync(user, 1))!);
        var challenge = await Form(client, "mfa/recover", ("email", Email), ("password", Password), ("backup", backup));
        var pending = Regex.Match(await challenge.Content.ReadAsStringAsync(Token), "<code>([^<]+)").Groups[1].Value;
        Assert.NotEmpty(pending);
        using var other = host.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await LoginMfa(other, key);
        var page = await other.GetAsync("/account/logout", Token);
        Assert.Equal(HttpStatusCode.Redirect, (await Post(other, "/account/logout?handler=All",
            new() { ["__RequestVerificationToken"] = await Field(page) })).StatusCode);
        Assert.Contains("Verification failed", await (await Form(client, "mfa/recover", ("code", AuthenticatorCode(pending))))
            .Content.ReadAsStringAsync(Token));
        await LoginMfa(client, key, 1);
    });
}
