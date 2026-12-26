using WebApi.IntegrationTests.PostgreSql.Email;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Application.Abstractions.Email;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Persistence.Email;
using Persistence.Identity;
using WebApi.Authentication;

namespace WebApi.IntegrationTests.PostgreSql;

// Only the PostgreSQL fixture is shared. Each case owns its clock, keys, clients and host.
public abstract class OAuthTest(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected const string Callback = "https://client.example.test/callback";
    protected const string Email = "login-test@example.test";
    protected readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    protected sealed class TestClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }
    protected readonly TestClock clock = new();

    protected const string Password = "Synthetic test password 42";
    protected const string NewPassword = "A different synthetic password 45";
    protected const string Personal = "openid offline_access identity.account.read identity.sessions.read identity.sessions.manage";

    protected string Certificate(DirectoryInfo directory, string name, int days = 2)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(days));
        var path = Path.Combine(directory.FullName, name + ".pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, secret));
        return path;
    }

    protected async Task WithServerAsync(Func<WebApplicationFactory<Program>, HttpClient, Task> test,
        int readLimit = 120, int protocolLimit = 60, int capacity = 5000)
    {
        var directory = Directory.CreateTempSubdirectory("identity-oauth-");
        try
        {
            var config = new Dictionary<string, string?>
            {
                ["OAuth:Enabled"] = "true", ["OAuth:Issuer"] = "https://localhost",
                ["OAuth:Signing:Path"] = Certificate(directory, "signing"), ["OAuth:Signing:Password"] = secret,
                ["OAuth:Encryption:Path"] = Certificate(directory, "encryption"), ["OAuth:Encryption:Password"] = secret,
                ["OAuth:Resources:reports.read"] = "reports-api", ["OAuth:Clients:service:Kind"] = "Service",
                ["OAuth:Clients:service:Secret"] = secret, ["OAuth:Clients:service:Scopes:0"] = "reports.read",
                ["OAuth:Clients:reports:Kind"] = "Public", ["OAuth:Clients:reports:Refresh"] = "true",
                ["OAuth:Clients:reports:Scopes:0"] = "reports.read",
                ["OAuth:Clients:reports:RedirectUri"] = Callback, ["OAuth:Clients:reports:LogoutUri"] = Callback,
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
                b.ConfigureTestServices(services => services.AddSingleton<IDataProtectionProvider>(_ =>
                    DataProtectionProvider.Create(new DirectoryInfo(directory.FullName))));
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

    protected static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Token);
    }

    protected static async Task<HttpResponseMessage> Post(HttpClient client, string path, Dictionary<string,string> values)
    {
        using var form = new FormUrlEncodedContent(values);
        return await client.PostAsync(path, form, Token);
    }

    protected static async Task<string> Field(HttpResponseMessage response, string name = "__RequestVerificationToken")
    {
        var html = await response.Content.ReadAsStringAsync(Token);
        var match = Regex.Match(html, "name=\\\"" + name + "\\\"[^>]*value=\\\"([^\\\"]+)");
        Assert.True(match.Success);
        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    protected static async Task<Dictionary<string,string>> Code(HttpClient client, string id, string scopes,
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
                ["email"] = Email, ["password"] = Password
            });
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
            redirect = await client.GetAsync(signedIn.Headers.Location, Token);
        }
        if (scopes.Split(' ').Contains("offline_access"))
        {
            Assert.Equal(HttpStatusCode.OK, redirect.StatusCode);
            var fields = QueryHelpers.ParseQuery(new Uri(client.BaseAddress!, url).Query)
                .ToDictionary(p => p.Key, p => p.Value.ToString());
            fields["__RequestVerificationToken"] = await Field(redirect);
            fields["proof"] = await Field(redirect, "proof");
            fields["decision"] = "allow";
            redirect = await Post(client, "/connect/authorize", fields);
        }
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        var uri = redirect.Headers.Location!;
        Assert.Equal(Callback, uri.GetLeftPart(UriPartial.Path));
        return new() { ["client_id"] = id, ["code"] = QueryHelpers.ParseQuery(uri.Query)["code"].ToString(),
            ["code_verifier"] = verifier, ["redirect_uri"] = Callback, ["grant_type"] = "authorization_code" };
    }

    protected static async Task<HttpResponseMessage> Login(HttpClient client, string email = Email)
    {
        var form = await client.GetAsync("/account/login", Token);
        return await Post(client, "/account/login", new() { ["email"] = email, ["password"] = Password,
            ["__RequestVerificationToken"] = await Field(form) });
    }

    protected static async Task<JsonElement> AuthorizePersonal(HttpClient client)
    {
        var result = await Json(await Post(client, "/connect/token", await Code(client, "portal", Personal, true)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.GetProperty("access_token").GetString());
        return result;
    }

    protected static Task<HttpResponseMessage> Refresh(HttpClient client, JsonElement result) =>
        Post(client, "/connect/token", new() { ["client_id"] = "portal", ["grant_type"] = "refresh_token",
            ["refresh_token"] = result.GetProperty("refresh_token").GetString()! });

    protected static async Task<HttpResponseMessage> Form(HttpClient client, string operation,
        params (string Key, string Value)[] fields)
    {
        var path = "/account/" + operation;
        var page = await client.GetAsync(path, Token);
        Assert.True(page.Headers.CacheControl?.NoStore);
        var values = fields.ToDictionary(x => x.Key, x => x.Value);
        values["__RequestVerificationToken"] = await Field(page);
        return await Post(client, path, values);
    }

    protected static async Task<string> Deliver(WebApplicationFactory<Program> host, EmailPurpose purpose)
    {
        using var scope = host.Services.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<ConfirmationEmailJobProcessor>();
        Assert.True(await processor.ProcessNextAsync(EmailJobTestData.Lease, Token));
        var sender = EmailJobTestData.Sender(scope);
        Assert.Equal(purpose, Assert.Single(sender.Purposes));
        return Assert.Single(sender.Messages).Code;
    }

    // Simulate a separate authenticator. The server uses Identity's native provider.
    protected static string AuthenticatorCode(string key, int offset = 0)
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

    protected static async Task<string> EnableAsync(IServiceProvider services, Guid id)
    {
        var manager = services.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await manager.FindByIdAsync(id.ToString()))!;
        Assert.True((await manager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        Assert.True((await manager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        return (await manager.GetAuthenticatorKeyAsync(user))!;
    }

    // Use increasing steps within each flow so crossing a 30s boundary cannot repeat a code.
    protected static async Task LoginMfa(HttpClient client, string key, int offset = 0)
    {
        var page = await Login(client);
        Assert.Equal(HttpStatusCode.Redirect, (await Post(client, "/account/login", new()
        {
            ["code"] = AuthenticatorCode(key, offset), ["__RequestVerificationToken"] = await Field(page)
        })).StatusCode);
    }
}
