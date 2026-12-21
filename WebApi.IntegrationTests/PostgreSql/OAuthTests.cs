using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Microsoft.Extensions.Options;
using WebApi.Authentication;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed partial class OAuthTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Callback = "https://client.example.test/callback";
    private const string Email = "login-test@example.test";
    private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private sealed class TestClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }
    private readonly TestClock clock = new();

    private async Task WithServerAsync(Func<WebApplicationFactory<Program>, HttpClient, Task> test,
        int readLimit = 120, int protocolLimit = 60, int capacity = 5000)
    {
        var directory = Directory.CreateTempSubdirectory("identity-oauth-");
        try
        {
            string Certificate(string name)
            {
                using var rsa = RSA.Create(2048);
                var request = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
                var path = Path.Combine(directory.FullName, name + ".pfx");
                File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, secret));
                return path;
            }

            var config = new Dictionary<string, string?>
            {
                ["OAuth:Enabled"] = "true", ["OAuth:Issuer"] = "https://localhost",
                ["OAuth:Signing:Path"] = Certificate("signing"), ["OAuth:Signing:Password"] = secret,
                ["OAuth:Encryption:Path"] = Certificate("encryption"), ["OAuth:Encryption:Password"] = secret,
                ["OAuth:Resources:reports.read"] = "reports-api", ["OAuth:Clients:service:Kind"] = "Service",
                ["OAuth:Clients:service:Secret"] = secret, ["OAuth:Clients:service:Scopes:0"] = "reports.read",
                ["OAuth:Clients:portal:Kind"] = "Public", ["OAuth:Clients:portal:Refresh"] = "true",
                ["OAuth:Clients:portal:Scopes:0"] = "identity.account.read",
                ["OAuth:Clients:portal:Scopes:1"] = "identity.sessions.read",
                ["OAuth:Clients:portal:Scopes:2"] = "identity.sessions.manage",
                ["OAuth:Clients:portal:RedirectUri"] = Callback, ["OAuth:Clients:portal:LogoutUri"] = Callback,
                ["OAuth:Clients:admin:Kind"] = "Admin", ["OAuth:Clients:admin:Secret"] = secret,
                ["OAuth:Clients:admin:RedirectUri"] = Callback, ["OAuth:Clients:admin:LogoutUri"] = Callback,
                ["ConfirmationEmailPolicy:MaxActiveJobs"] = capacity.ToString(),
                ["OAuth:Limits:Account"] = "50",
                ["OAuth:Limits:Read"] = readLimit.ToString(),
                ["OAuth:Limits:Protocol"] = protocolLimit.ToString()
            };
            await using var host = Api.WithWebHostBuilder(b =>
            {
                foreach (var pair in config) b.UseSetting(pair.Key, pair.Value);
                b.ConfigureServices(services => services.AddSingleton<TimeProvider>(clock));
            });
            using var client = host.CreateClient(new WebApplicationFactoryClientOptions
                { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            using (var scope = host.Services.CreateScope())
                await Provisioning.ClientsAsync(scope.ServiceProvider,
                    new ConfigurationBuilder().AddInMemoryCollection(config).Build().GetSection("OAuth"), Token);
            await test(host, client);
            foreach (var item in Api.Logs.Events)
            {
                Assert.DoesNotContain(secret, item.ToString());
                Assert.DoesNotContain(Email, item.ToString());
            }
        }
        finally { directory.Delete(true); }
    }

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

    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, Dictionary<string,string> values)
    {
        using var form = new FormUrlEncodedContent(values);
        return await client.PostAsync(path, form, Token);
    }

    private static async Task<string> Field(HttpResponseMessage response, string name = "__RequestVerificationToken")
    {
        var html = await response.Content.ReadAsStringAsync(Token);
        var match = Regex.Match(html, "name=\\\"" + name + "\\\"[^>]*value=\\\"([^\\\"]+)");
        Assert.True(match.Success);
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static async Task<Dictionary<string,string>> Code(HttpClient client, string id, string scopes,
        bool interactive = false)
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var url = QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string,string?>
        {
            ["response_type"] = "code", ["client_id"] = id, ["redirect_uri"] = Callback, ["scope"] = scopes,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["nonce"] = Guid.NewGuid().ToString("N")
        });
        var redirect = await client.GetAsync(url, Token);
        if (interactive)
        {
            Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
            var login = redirect.Headers.Location!;
            var page = await client.GetAsync(login, Token);
            var signedIn = await Post(client, login.OriginalString, new()
            {
                ["__RequestVerificationToken"] = await Field(page),
                ["email"] = Email, ["password"] = "Synthetic test password 42"
            });
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
            redirect = await client.GetAsync(signedIn.Headers.Location, Token);
        }
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        var uri = redirect.Headers.Location!;
        Assert.Equal(Callback, uri.GetLeftPart(UriPartial.Path));
        return new() { ["client_id"] = id, ["code"] = QueryHelpers.ParseQuery(uri.Query)["code"].ToString(),
            ["code_verifier"] = verifier, ["redirect_uri"] = Callback, ["grant_type"] = "authorization_code" };
    }

    private static async Task<HttpResponseMessage> Login(HttpClient client, string email = Email)
    {
        var form = await client.GetAsync("/account/login", Token);
        return await Post(client, "/account/login", new() { ["email"] = email, ["password"] = "Synthetic test password 42",
            ["__RequestVerificationToken"] = await Field(form) });
    }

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
                     next, revoked, "Synthetic test password 42", login.GetProperty("id_token").GetString()! })
            Assert.DoesNotContain(sensitive, logs);
    });
}
