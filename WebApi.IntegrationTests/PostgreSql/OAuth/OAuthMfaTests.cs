using System.Net;
using System.Text.RegularExpressions;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class OAuthMfaTests(PostgreSqlFixture fixture) : OAuthTest(fixture)
{
    private static string InvalidCode(string key)
    {
        var valid = Enumerable.Range(-3, 7).Select(i => AuthenticatorCode(key, i)).ToHashSet();
        return Enumerable.Range(0, 8).Select(i => i.ToString("D6")).First(c => !valid.Contains(c));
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
