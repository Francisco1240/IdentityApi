using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace WebApi.IntegrationTests;

public sealed class DeploymentTests
{
    [Fact]
    public async Task Maintenance_DisablesWorkersAndAllRoutesExceptLiveness()
    {
        await using var factory = new ApiFactory();
        await using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Maintenance", "true");
            b.UseSetting("OAuth:Enabled", "true");
        });
        using var client = host.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", ct)).StatusCode);
        foreach (var path in new[] { "/health/ready", "/account/login", "/connect/token", "/api/users/register" })
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsync(path, null, ct)).StatusCode);
        Assert.DoesNotContain(host.Services.GetServices<IHostedService>(), s =>
            s.GetType().Assembly == typeof(Program).Assembly);
        Assert.False(host.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value.AutoGenerateKeys);
    }

    [Fact]
    public async Task Production_RequiresCatalogAndProtectedRing_AndReadsOldWrappedKeys()
    {
        var directory = Directory.CreateTempSubdirectory("identity-ring-");
        try
        {
            var path = Path.Combine(directory.FullName, "catalog.txt");
            File.WriteAllLines(path, Enumerable.Range(0, 3000).Select(i => Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i)))));
            var pin = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            string Certificate(string name)
            {
                using var rsa = RSA.Create(2048);
                var request = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                var file = Path.Combine(directory.FullName, name + ".pfx");
                File.WriteAllBytes(file, cert.Export(X509ContentType.Pfx, password));
                return file;
            }
            var first = Certificate("first");
            var next = Certificate("next");
            await using var factory = new ApiFactory(keysPath: directory.FullName);
            WebApplicationFactory<Program> Start(string cert, string? old = null, string? hash = null,
                string hosts = "localhost", int ageDays = 0) =>
                factory.WithWebHostBuilder(b =>
                {
                    b.UseEnvironment("Production");
                    b.UseSetting("AllowedHosts", hosts);
                    b.UseSetting("DataProtection:InitializeEmptyRing", (cert == first).ToString());
                    b.UseSetting("PasswordCatalog:Path", path);
                    b.UseSetting("PasswordCatalog:Sha256", hash ?? pin);
                    b.UseSetting("PasswordCatalog:PublishedAtUtc", DateTimeOffset.UtcNow.AddDays(-ageDays).ToString("O"));
                    b.UseSetting("DataProtection:Certificate:Path", cert);
                    b.UseSetting("DataProtection:Certificate:Password", password);
                    if (old != null)
                    {
                        b.UseSetting("DataProtection:PreviousCertificate:Path", old);
                        b.UseSetting("DataProtection:PreviousCertificate:Password", password);
                    }
                });
            static IDataProtector Protector(WebApplicationFactory<Program> app) =>
                app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("rotation");
            await using var invalid = Start(first, hash: "invalid");
            Assert.ThrowsAny<InvalidOperationException>(() => invalid.Services);
            await using var stale = Start(first, ageDays: 91);
            Assert.ThrowsAny<InvalidOperationException>(() => stale.Services);
            await using var future = Start(first, ageDays: -1);
            Assert.ThrowsAny<InvalidOperationException>(() => future.Services);
            await using var wildcard = Start(first, hosts: "*");
            Assert.Throws<InvalidOperationException>(() => wildcard.Services);
            string value;
            await using (var host = Start(first))
                value = Protector(host).Protect("durable");
            Assert.Contains("encryptedSecret", File.ReadAllText(Assert.Single(directory.GetFiles("key-*.xml")).FullName));
            await using var unreadable = Start(next);
            Assert.ThrowsAny<InvalidOperationException>(() => unreadable.Services);
            await using var rotated = Start(next, first);
            Assert.Equal("durable", Protector(rotated).Unprotect(value));
        }
        finally { directory.Delete(true); }
    }
}
