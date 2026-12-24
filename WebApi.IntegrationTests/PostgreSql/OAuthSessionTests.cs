using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class OAuthSessionTests(PostgreSqlFixture fixture) : OAuthTest(fixture)
{
    [Theory]
    [InlineData("/account/logout", false)]
    [InlineData("/connect/endsession", false)]
    [InlineData("/account/logout?handler=All", true)]
    [InlineData("/api/account/sessions", true)]
    public Task TemporaryLockout_AllowsOnlyDefensiveRevocation(string path, bool all) =>
        WithServerAsync(async (host, client) =>
        {
            using var setup = host.Services.CreateScope();
            var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
            var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            using var second = host.CreateClient(new WebApplicationFactoryClientOptions
                { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            var firstGrant = await AuthorizePersonal(client);
            var otherGrant = await AuthorizePersonal(second);
            second.DefaultRequestHeaders.Authorization = null;
            var account = db.Users.Where(u => u.Id == id);
            await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, DateTimeOffset.UtcNow.AddMinutes(10)), Token);

            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/account", Token)).StatusCode);
            if (path == "/api/account/sessions")
                Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(path, Token)).StatusCode);
            else
            {
                client.DefaultRequestHeaders.Authorization = null;
                Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/account", Token)).StatusCode);
                var page = await client.GetAsync(path, Token);
                var response = await Post(client, path, new() { ["__RequestVerificationToken"] = await Field(page) });
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            }
            Assert.True(await account.AnyAsync(u => u.LockoutEnd > DateTimeOffset.UtcNow, Token));
            Assert.Equal(all ? 2 : 1, await db.Set<UserSession>().CountAsync(s => s.RevokedAtUtc != null, Token));
            await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, (DateTimeOffset?)null), Token);
            client.DefaultRequestHeaders.Authorization = null;
            Assert.Equal(HttpStatusCode.BadRequest, (await Refresh(client, firstGrant)).StatusCode);
            Assert.Equal(all ? HttpStatusCode.BadRequest : HttpStatusCode.OK, (await Refresh(second, otherGrant)).StatusCode);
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
            // The same subject has another expired session with no live grant.
            var unlinked = new UserSession
            {
                UserId = id, AuthenticationMethod = "pwd",
                AuthenticatedAtUtc = DateTimeOffset.UtcNow.AddHours(-2),
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(-1)
            };
            db.Add(unlinked);
            await db.SaveChangesAsync(Token);
            var renewed = await Json(await Refresh(device, offline));
            await AuthorizePersonal(client);
            const string account = "/api/account";
            Assert.Equal(id, (await Json(await client.GetAsync(account, Token))).GetProperty("id").GetGuid());
            var sessions = await Json(await client.GetAsync(account + "/sessions", Token));
            Assert.Equal(2, sessions.GetArrayLength());
            var listed = sessions.EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToArray();
            Assert.Contains(old.Id, listed);
            Assert.DoesNotContain(unlinked.Id, listed);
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
}
