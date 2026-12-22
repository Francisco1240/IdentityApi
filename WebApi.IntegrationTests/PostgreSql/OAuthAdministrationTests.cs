using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Application.Administration;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;
using WebApi.Authentication;

namespace WebApi.IntegrationTests.PostgreSql;

public sealed partial class OAuthTests
{
    // Simulate a separate authenticator. The server uses Identity's native provider.
    private static string AuthenticatorCode(string key, int offset = 0)
    {
        var bytes = new List<byte>();
        int bits = 0, buffer = 0;
        foreach (var c in key.ToUpperInvariant())
        {
            buffer = (buffer << 5) | "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c);
            bits += 5;
            if (bits >= 8) bytes.Add((byte)(buffer >> (bits -= 8)));
        }
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + offset);
        var mac = HMACSHA1.HashData(bytes.ToArray(), counter);
        var value = BinaryPrimitives.ReadUInt32BigEndian(mac.AsSpan(mac[^1] & 15)) & 0x7fffffff;
        return (value % 1000000).ToString("D6");
    }

    [Fact]
    public Task MfaRoot_Administration_ConcurrencyPreconditions_AuditAndLogout() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var root = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var other = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, "member@example.test");
        using (var attempt = host.Services.CreateScope())
            await Assert.ThrowsAsync<InvalidOperationException>(() => Provisioning.RootAsync(attempt.ServiceProvider, root, Token));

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
}
