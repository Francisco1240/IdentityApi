using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using WebApi.Authentication;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class OAuthTests(PostgreSqlFixture fixture) : OAuthTest(fixture)
{
    [Fact]
    public Task Refresh_ReducingScopesCannotSwitchTheResource() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var code = await Code(client, "reports", "openid offline_access reports.read", true);
        var original = await Json(await Post(client, "/connect/token", code));
        var renewed = await Json(await Post(client, "/connect/token", new()
        {
            ["client_id"] = "reports", ["grant_type"] = "refresh_token", ["scope"] = "openid",
            ["refresh_token"] = original.GetProperty("refresh_token").GetString()!
        }));
        static JsonElement Payload(JsonElement response) => JsonSerializer.Deserialize<JsonElement>(
            WebEncoders.Base64UrlDecode(response.GetProperty("access_token").GetString()!.Split('.')[1]));
        Assert.Equal("reports-api", Payload(original).GetProperty("aud").GetString());
        Assert.Equal("reports-api", Payload(renewed).GetProperty("aud").GetString());
        Assert.DoesNotContain("reports.read", Payload(renewed).GetProperty("scope").GetString()!.Split(' '));
    });

    [Fact]
    public Task Rotation_PreservesExistingRefreshAndPublishesBothSigningKeys() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        var offline = await AuthorizePersonal(client);
        var config = host.Services.GetRequiredService<IConfiguration>().GetSection("OAuth");
        await Provisioning.ClientsAsync(setup.ServiceProvider, config, Token);
        var directory = Directory.GetParent(config["Signing:Path"]!)!;
        await using var replica = host.WithWebHostBuilder(b =>
        {
            foreach (var purpose in new[] { "Signing", "Encryption" })
            {
                b.UseSetting($"OAuth:Previous{purpose}:Path", config[purpose + ":Path"]);
                b.UseSetting($"OAuth:Previous{purpose}:Password", secret);
                b.UseSetting($"OAuth:{purpose}:Path", Certificate(directory, "next" + purpose, 10));
            }
        });
        using var other = replica.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var discovery = await other.GetFromJsonAsync<JsonElement>("/.well-known/openid-configuration", Token);
        var keys = await other.GetFromJsonAsync<JsonElement>(discovery.GetProperty("jwks_uri").GetString(), Token);
        Assert.Equal(2, keys.GetProperty("keys").GetArrayLength());
        var renewed = await Json(await Refresh(other, offline));
        static string Kid(JsonElement response) => JsonSerializer.Deserialize<JsonElement>(
            WebEncoders.Base64UrlDecode(response.GetProperty("access_token").GetString()!.Split('.')[0])).GetProperty("kid").GetString()!;
        Assert.NotEqual(Kid(offline), Kid(renewed));
    });

    [Fact]
    public Task TokenThrottle_AppliesBeforeClientAuthentication_HealthRemainsAvailable() =>
        WithServerAsync(async (host, client) =>
        {
            var bad = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
            Assert.Equal(HttpStatusCode.BadRequest, (await Post(client, "/connect/token", bad)).StatusCode);
            var rejected = await Post(client, "/connect/token", bad);
            Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
            Assert.NotNull(rejected.Headers.RetryAfter);
            Assert.True(rejected.Headers.CacheControl?.NoStore);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready", Token)).StatusCode);
        }, protocolLimit: 1);

    [Fact]
    public Task Discovery_ServiceAudience_SecretAndScopeEnforcement() => WithServerAsync(async (host, client) =>
    {
        using var scope = host.Services.CreateScope();
        var mixed = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Resources:reports.read"] = "reports-api", ["Clients:mixed:Kind"] = "Public",
            ["Clients:mixed:RedirectUri"] = Callback, ["Clients:mixed:LogoutUri"] = Callback,
            ["Clients:mixed:Scopes:0"] = "identity.account.read", ["Clients:mixed:Scopes:1"] = "reports.read"
        }).Build();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Provisioning.ClientsAsync(scope.ServiceProvider, mixed, Token));
        Assert.Equal("Each client must target one API.", error.Message);
        var discovery = await client.GetFromJsonAsync<JsonElement>("/.well-known/openid-configuration", Token);
        Assert.Equal("S256", Assert.Single(discovery.GetProperty("code_challenge_methods_supported").EnumerateArray()).GetString());
        var keys = await client.GetFromJsonAsync<JsonElement>(discovery.GetProperty("jwks_uri").GetString(), Token);
        Assert.False(Assert.Single(keys.GetProperty("keys").EnumerateArray()).TryGetProperty("d", out _));
        var data = new Dictionary<string,string> { ["grant_type"] = "client_credentials", ["client_id"] = "service",
            ["client_secret"] = secret, ["scope"] = "reports.read" };
        var response = await Post(client, "/connect/token", data);
        var payload = await Json(response);
        Assert.False(payload.TryGetProperty("refresh_token", out _));
        var access = payload.GetProperty("access_token").GetString()!;
        var claims = JsonSerializer.Deserialize<JsonElement>(WebEncoders.Base64UrlDecode(access.Split('.')[1]));
        Assert.Equal("reports-api", claims.GetProperty("aud").GetString());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/admin/users", Token)).StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        data["scope"] = "identity.users.read";
        Assert.False((await Post(client, "/connect/token", data)).IsSuccessStatusCode);
        data["scope"] = "reports.read";
        data["client_secret"] = "wrong";
        Assert.False((await Post(client, "/connect/token", data)).IsSuccessStatusCode);
    });

    [Fact]
    public Task Lockout_MissingPkce_AndUnregisteredRedirectAreRejected() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        for (int i = 0; i < 5; i++)
        {
            var page = await client.GetAsync("/account/login", Token);
            var response = await Post(client, "/account/login", new()
            {
                ["__RequestVerificationToken"] = await Field(page), ["email"] = Email, ["password"] = "invalid"
            });
            Assert.Contains("Unable to sign in", await response.Content.ReadAsStringAsync(Token));
        }
        using var other = host.Services.CreateScope();
        var users = other.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Persistence.Identity.ApplicationUser>>();
        Assert.True(await users.IsLockedOutAsync((await users.FindByIdAsync(id.ToString()))!));
        Assert.Contains("Unable to sign in", await (await Login(client)).Content.ReadAsStringAsync(Token));
        var request = "/connect/authorize?client_id=portal&response_type=code&scope=openid&redirect_uri=";
        var invalid = await client.GetAsync(request + "https://invalid.example.test/", Token);
        Assert.Null(invalid.Headers.Location);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var pkce = await client.GetAsync(request + Callback, Token);
        Assert.Null(pkce.Headers.Location);
        Assert.Equal(HttpStatusCode.BadRequest, pkce.StatusCode);
        Assert.Contains("invalid_request", await pkce.Content.ReadAsStringAsync(Token));
        var plain = await client.GetAsync(request + Callback + "&code_challenge_method=plain&code_challenge=" +
            WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)), Token);
        Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
        Assert.Contains("invalid_request", await plain.Content.ReadAsStringAsync(Token));
    });

    [Fact]
    public Task OfflineConsent_RequiresInteractionAndBindsTheApprovedScopes() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        await Login(client);
        var fields = new Dictionary<string, string>
        {
            ["client_id"] = "portal", ["response_type"] = "code", ["redirect_uri"] = Callback,
            ["scope"] = "openid offline_access", ["prompt"] = "none", ["code_challenge_method"] = "S256",
            ["code_challenge"] = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32))
        };
        async Task Denied(string error)
        {
            var response = await Post(client, "/connect/authorize", fields);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal(error, QueryHelpers.ParseQuery(response.Headers.Location!.Query)["error"].ToString());
        }
        await Denied("consent_required");
        fields["prompt"] = "consent";
        var page = await Post(client, "/connect/authorize", fields);
        fields["proof"] = await Field(page, "proof");
        fields["__RequestVerificationToken"] = await Field(page);
        fields["decision"] = "deny";
        await Denied("access_denied");
        fields["decision"] = "allow";
        fields["scope"] += " identity.sessions.manage";
        await Denied("access_denied");
    });

    [Fact]
    public Task BrowserCode_RefreshRotation_UserInfoAndRevocation() => WithServerAsync(async (host, client) =>
    {
        using var setup = host.Services.CreateScope();
        var user = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, Email);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(client, "/account/login", new())).StatusCode);
        var wrong = await Code(client, "portal", "openid", interactive: true);
        wrong["code_verifier"] = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        Assert.False((await Post(client, "/connect/token", wrong)).IsSuccessStatusCode);
        var code = await Code(client, "portal", "openid email offline_access");
        var login = await Json(await Post(client, "/connect/token", code));
        var access = login.GetProperty("access_token").GetString()!;
        Assert.True(login.TryGetProperty("id_token", out _));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        var info = await Json(await client.GetAsync("/connect/userinfo", Token));
        Assert.Equal(user.ToString(), info.GetProperty("sub").GetString());
        Assert.Equal(Email, info.GetProperty("email").GetString());
        client.DefaultRequestHeaders.Authorization = null;
        var refresh = new Dictionary<string,string> { ["client_id"] = "portal", ["grant_type"] = "refresh_token",
            ["refresh_token"] = login.GetProperty("refresh_token").GetString()! };
        var server = host.Services.GetRequiredService<IOptionsMonitor<OpenIddictServerOptions>>().CurrentValue;
        var issuanceClock = new TestClock { Offset = TimeSpan.FromMinutes(1) };
        server.TimeProvider = issuanceClock;
        var renewed = await Json(await Post(client, "/connect/token", refresh));
        issuanceClock.Offset = TimeSpan.Zero;
        var next = renewed.GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(refresh["refresh_token"], next);
        var tokens = setup.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var expiry = new List<DateTimeOffset>();
        await foreach (var item in tokens.FindBySubjectAsync(user.ToString(), Token))
        {
            if (await tokens.GetTypeAsync(item, Token) == OpenIddictConstants.TokenTypeIdentifiers.RefreshToken)
                expiry.Add((await tokens.GetExpirationDateAsync(item, Token))!.Value);
        }
        Assert.Equal(2, expiry.Count);
        Assert.Equal(expiry[0].ToUnixTimeSeconds(), expiry[1].ToUnixTimeSeconds());
        Assert.InRange(expiry[0], DateTimeOffset.UtcNow.AddDays(7).AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(7));
        Assert.False((await Post(client, "/connect/token", refresh)).IsSuccessStatusCode);
        Assert.False((await Post(client, "/connect/token", new(refresh) { ["refresh_token"] = next })).IsSuccessStatusCode);
        Assert.False((await Post(client, "/connect/token", code)).IsSuccessStatusCode);
        var separate = await Json(await Post(client, "/connect/token", await Code(client, "portal", "openid offline_access")));
        var revoked = separate.GetProperty("refresh_token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await Post(client, "/connect/revocation",
            new() { ["client_id"] = "portal", ["token"] = revoked })).StatusCode);
        Assert.False((await Post(client, "/connect/token", new(refresh) { ["refresh_token"] = revoked })).IsSuccessStatusCode);
        var logs = string.Join("\n", Api.Logs.Events.Select(e => e.ToString()));
        foreach (var sensitive in new[] { access, code["code"], code["code_verifier"], refresh["refresh_token"],
                     next, revoked, Password, login.GetProperty("id_token").GetString()! })
            Assert.DoesNotContain(sensitive, logs);
    });
}
