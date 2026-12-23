using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Application.Abstractions.Email;
using Application.Abstractions.Identity;
using Application.Administration;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using Persistence;
using Persistence.Email;
using Persistence.Identity;
using WebApi.Authentication;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class OAuthAdministrationTests(PostgreSqlFixture fixture) : OAuthTest(fixture)
{
    [Fact]
    public Task MfaRoot_Administration_ConcurrencyPreconditions_AuditAndLogout() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var root = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var other = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, "member@example.test");
        using (var attempt = host.Services.CreateScope())
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Provisioning.RootAsync(attempt.ServiceProvider, root, Token));
            Assert.Equal("An active MFA account is required.", error.Message);
        }

        Assert.Equal(HttpStatusCode.Redirect, (await Login(client)).StatusCode);
        var page = await client.GetAsync("/account/mfa", Token);
        var setupKey = await Post(client, "/account/mfa", new()
        {
            ["password"] = "Synthetic test password 42", ["__RequestVerificationToken"] = await Field(page)
        });
        var key = Regex.Match(await setupKey.Content.ReadAsStringAsync(Token), "<code>([^<]+)").Groups[1].Value;
        Assert.NotEmpty(key);
        var stored = await setup.ServiceProvider.GetRequiredService<ApplicationDbContext>().UserTokens
            .Where(t => t.UserId == root).Select(t => t.Value).SingleAsync(Token);
        Assert.NotNull(stored);
        Assert.DoesNotContain(key, stored);
        var enrollment = await Post(client, "/account/mfa", new()
        {
            ["code"] = AuthenticatorCode(key, -1), ["proof"] = await Field(setupKey, "proof"),
            ["__RequestVerificationToken"] = await Field(setupKey)
        });
        Assert.Equal(HttpStatusCode.Redirect, enrollment.StatusCode);
        using (var provision = host.Services.CreateScope())
            await Provisioning.RootAsync(provision.ServiceProvider, root, Token);

        // Leave one minute of freshness at issuance, independently of the access token lifetime.
        var cookies = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme);
        var original = cookies.Events.OnSigningIn;
        cookies.Events.OnSigningIn = async context =>
        {
            await original(context);
            context.Principal!.SetClaim("identity_started", DateTimeOffset.UtcNow.AddMinutes(-14).ToUnixTimeSeconds().ToString());
        };
        var second = await Login(client);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await Post(client, "/account/login", new()
        {
            ["code"] = AuthenticatorCode(key), ["__RequestVerificationToken"] = await Field(second)
        })).StatusCode);

        const string roles = "/api/admin/roles";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(roles, Token)).StatusCode);
        var code = await Code(client, "admin",
            "openid identity.users.read identity.roles.read identity.roles.manage identity.memberships.manage");
        code["client_secret"] = secret;
        var payload = await Json(await Post(client, "/connect/token", code));
        Assert.False(payload.TryGetProperty("refresh_token", out _));
        var bearer = new AuthenticationHeaderValue("Bearer", payload.GetProperty("access_token").GetString());
        client.DefaultRequestHeaders.Authorization = bearer;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(roles, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/users", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/users/" + other, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(roles, new { name = "identity.fake" }, Token)).StatusCode);
        var created = await client.PostAsJsonAsync(roles, new { name = "Writers" }, Token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var path = created.Headers.Location!;
        var role = (await created.Content.ReadFromJsonAsync<RoleDto>(Token))!;
        var tag = (await client.GetAsync(path, Token)).Headers.ETag!;
        Assert.Equal((HttpStatusCode)428, (await client.DeleteAsync(path, Token)).StatusCode);
        client.DefaultRequestHeaders.IfMatch.Add(tag);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(path, new { name = "Reader" }, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.DeleteAsync(path, Token)).StatusCode);
        client.DefaultRequestHeaders.IfMatch.Clear();
        var membership = $"/api/admin/users/{other}/roles/{role.Id}";
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync(membership, null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(roles + "/" + role.Id + "/users", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"/api/admin/users/{root}/roles/{ProtectedRoles.Root}", Token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsync($"/api/admin/users/{other}/roles/{ProtectedRoles.Admin}", null, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(membership, Token)).StatusCode);
        client.DefaultRequestHeaders.IfMatch.Add((await client.GetAsync(path, Token)).Headers.ETag!);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path, Token)).StatusCode);
        client.DefaultRequestHeaders.IfMatch.Clear();
        var audit = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>().Set<SecurityAuditEvent>();
        Assert.Equal(5, await audit.CountAsync(a => a.ActorId == root && a.Client == "admin", Token));
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "SecurityAuditEvents" ADD CONSTRAINT reject_new_audit CHECK ("Action" <> 'create') NOT VALID
            """, Token);
        try
        {
            var rejected = await client.PostAsJsonAsync(roles, new { name = "rollback" }, Token);
            Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
            Assert.False(await db.Roles.AnyAsync(r => r.Name == "rollback", Token));
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"SecurityAuditEvents\" DROP CONSTRAINT reject_new_audit", CancellationToken.None);
        }

        // Expire recent authentication while a command is waiting for the database lock.
        await using (var held = await db.Database.BeginTransactionAsync(Token))
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(600, 1)", Token);
            var delayed = client.PostAsJsonAsync(roles, new { name = "delayed" }, Token);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(Token);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            while (!await db.Database.SqlQueryRaw<bool>(
                """SELECT EXISTS (SELECT FROM pg_locks WHERE locktype = 'advisory' AND classid = 600 AND objid = 1 AND NOT granted) AS "Value" """)
                .SingleAsync(wait.Token))
                Assert.False(delayed.IsCompleted);
            clock.Offset = TimeSpan.FromSeconds(61);
            await held.CommitAsync(Token);
            Assert.Equal(HttpStatusCode.Forbidden, (await delayed).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(roles, Token)).StatusCode);
            Assert.False(await db.Roles.AnyAsync(r => r.Name == "delayed", Token));
            clock.Offset = TimeSpan.Zero;
        }
        client.DefaultRequestHeaders.Authorization = null;
        var logout = await client.GetAsync("/account/logout", Token);
        Assert.Equal(HttpStatusCode.Redirect, (await Post(client, "/account/logout",
            new() { ["__RequestVerificationToken"] = await Field(logout) })).StatusCode);
        client.DefaultRequestHeaders.Authorization = bearer;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(roles, Token)).StatusCode);
    });

    [Fact]
    public Task CompetingRoots_CannotRevokeEachOtherAndLoseTheLastRoot() => WithServerAsync(async (host, first) =>
    {
        using var second = host.CreateClient(new WebApplicationFactoryClientOptions
            { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        async Task<Guid> Prepare(HttpClient client, string email, Guid? previous)
        {
            using var scope = host.Services.CreateScope();
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var id = await AdministrationTests.CreateActiveAsync(scope.ServiceProvider, email);
            var user = (await manager.FindByIdAsync(id.ToString()))!;
            Assert.True((await manager.ResetAuthenticatorKeyAsync(user)).Succeeded);
            Assert.True((await manager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
            var key = (await manager.GetAuthenticatorKeyAsync(user))!;
            if (previous is null)
                await Provisioning.RootAsync(scope.ServiceProvider, id, Token);
            else
                Assert.Equal(HttpStatusCode.NoContent, (await first.PutAsync(PathFor(id), null, Token)).StatusCode);
            var form = await Login(client, email);
            var mfa = await Post(client, "/account/login", new()
            {
                ["code"] = AuthenticatorCode(key), ["__RequestVerificationToken"] = await Field(form)
            });
            Assert.Equal(HttpStatusCode.Redirect, mfa.StatusCode);
            var code = await Code(client, "admin", "openid identity.memberships.manage identity.roles.read");
            code["client_secret"] = secret;
            var payload = await Json(await Post(client, "/connect/token", code));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.GetProperty("access_token").GetString());
            return id;
        }
        static string PathFor(Guid user) => $"/api/admin/users/{user}/roles/{ProtectedRoles.Root}";
        var a = await Prepare(first, Email, null);
        var b = await Prepare(second, "second@example.test", a);
        foreach (var client in new[] { first, second })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/roles", Token)).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/admin/roles", Token)).StatusCode);
        }
        var results = await Task.WhenAll(first.DeleteAsync(PathFor(b), Token), second.DeleteAsync(PathFor(a), Token));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.NoContent);
        Assert.Single(results, r => r.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized);
        using var read = host.Services.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var root = await db.UserRoles.SingleAsync(m => m.RoleId == ProtectedRoles.Root, Token);
        var revoked = root.UserId == a ? second : first;
        Assert.Equal(HttpStatusCode.Unauthorized, (await revoked.GetAsync("/api/admin/roles", Token)).StatusCode);
    }, readLimit: 1);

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
}
