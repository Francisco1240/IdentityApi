using WebApi.IntegrationTests.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Persistence.Identity;
using WebApi.Authentication;
using WebApi.Observability;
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
            Dictionary<string, string?> Settings(string cert, string? old = null)
            {
                var settings = new Dictionary<string, string?>
                {
                    ["AllowedHosts"] = "localhost",
                    ["DataProtection:KeysPath"] = directory.FullName,
                    ["DataProtection:InitializeEmptyRing"] = (cert == first).ToString(),
                    ["PasswordCatalog:Path"] = path,
                    ["PasswordCatalog:Sha256"] = pin,
                    ["PasswordCatalog:PublishedAtUtc"] = DateTimeOffset.UtcNow.AddDays(-70).ToString("O"),
                    ["DataProtection:Certificate:Path"] = cert,
                    ["DataProtection:Certificate:Password"] = password
                };
                if (old != null)
                {
                    settings["DataProtection:PreviousCertificate:Path"] = old;
                    settings["DataProtection:PreviousCertificate:Password"] = password;
                }
                return settings;
            }

            WebApplicationFactory<Program> Start(string cert, string? old = null) =>
                factory.WithWebHostBuilder(b =>
                {
                    b.UseEnvironment(Environments.Production);
                    foreach (var pair in Settings(cert, old)) b.UseSetting(pair.Key, pair.Value);
                });

            // Program sanitizes startup failures. A disposed test host does not identify the rejected setting.
            async Task Validate(string cert, string? setting = null, string? value = null)
            {
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
                builder.Configuration.Sources.Clear();
                builder.Configuration.AddInMemoryCollection(Settings(cert));
                if (setting != null) builder.Configuration[setting] = value;
                builder.Services.AddSingleton<CompromisedPasswords>();
                builder.Services.AddSingleton(TimeProvider.System);
                var metrics = new DeploymentMetrics();
                builder.ConfigureProtection(false, metrics);
                await using var app = builder.Build();
                app.CheckDeployment(metrics);
            }
            static IDataProtector Protector(WebApplicationFactory<Program> app) =>
                app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("rotation");

            await Validate(first);
            var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Validate(first, "PasswordCatalog:Sha256", "invalid"));
            Assert.Equal("Invalid password catalog.", invalid.Message);
            foreach (var days in new[] { -91, 1 })
            {
                var age = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    Validate(first, "PasswordCatalog:PublishedAtUtc", DateTimeOffset.UtcNow.AddDays(days).ToString("O")));
                Assert.Equal("A current password catalog is required.", age.Message);
            }
            var wildcard = await Assert.ThrowsAsync<InvalidOperationException>(() => Validate(first, "AllowedHosts", "*"));
            Assert.Contains("Explicit hosts", wildcard.Message);
            var empty = await Assert.ThrowsAsync<InvalidOperationException>(() => Validate(next));
            Assert.Equal("Missing production key ring.", empty.Message);

            string value;
            await using (var host = Start(first))
                value = Protector(host).Protect("durable");
            Assert.Contains("encryptedSecret", File.ReadAllText(Assert.Single(directory.GetFiles("key-*.xml")).FullName));
            // Same protected ring and catalog. Only the wrapping certificate changes.
            await Validate(first);
            await Assert.ThrowsAsync<CryptographicException>(() => Validate(next));
            await using var rotated = Start(next, first);
            Assert.Equal("durable", Protector(rotated).Unprotect(value));
            using var measurements = new ActivationMeasurements(rotated.Services);
            measurements.ObserveDeployment();
            Assert.InRange(measurements.Security("password_catalog.age"), 70 * 86400, 71 * 86400);
            foreach (var slot in new[] { "Wrapping", "PreviousWrapping" })
                Assert.InRange(measurements.Security("certificate.remaining", "slot=" + slot), 1, 86400);
        }
        finally { directory.Delete(true); }
    }
}
