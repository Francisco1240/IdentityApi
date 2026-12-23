using WebApi.Observability;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Persistence.Identity;

namespace WebApi.Authentication;

internal static class DeploymentSecurity
{
    internal static void ConfigureProtection(this WebApplicationBuilder builder, bool maintenance, DeploymentMetrics deployment)
    {
        var config = builder.Configuration;
        var production = builder.Environment.IsProduction();
        var path = config["DataProtection:KeysPath"];
        var protection = builder.Services.AddDataProtection().SetApplicationName("IdentityApi");
        if (maintenance) protection.DisableAutomaticKeyGeneration();
        if (production)
        {
            var hosts = config["AllowedHosts"]?.Split(';', StringSplitOptions.TrimEntries);
            if (hosts is not { Length: > 0 } || hosts.Any(h => h.Contains('*') || Uri.CheckHostName(h) == UriHostNameType.Unknown) ||
                !Path.IsPathFullyQualified(path ?? "") || !Directory.Exists(path) ||
                config["DataProtection:Certificate:Path"] is null || config.GetValue<bool>("OAuth:DevelopmentCertificates"))
                throw new InvalidOperationException("Explicit hosts, persistent protected keys and production certificates required.");
        }
        if (!string.IsNullOrWhiteSpace(path)) protection.PersistKeysToFileSystem(new DirectoryInfo(path));
        if (config["DataProtection:Certificate:Path"] == null) return;

        var current = Load(config.GetSection("DataProtection:Certificate"));
        var previous = config["DataProtection:PreviousCertificate:Path"] is null ? null :
            Load(config.GetSection("DataProtection:PreviousCertificate"), decryptOnly: true);
        if (previous?.GetPublicKeyString() == current.GetPublicKeyString())
            throw new InvalidOperationException("Duplicate wrapping key.");
        deployment.Track("Wrapping", current);
        if (previous != null) deployment.Track("PreviousWrapping", previous);
        protection.ProtectKeysWithCertificate(current)
            .UnprotectKeysWithAnyCertificate(previous == null ? [current] : [current, previous]);
        foreach (var name in new[] { "Signing", "Encryption", "PreviousSigning", "PreviousEncryption" })
        {
            var section = config.GetSection("OAuth:" + name);
            if (!config.GetValue<bool>("OAuth:Enabled") || section["Path"] == null) continue;
            using var oauth = Load(section);
            if (oauth.GetPublicKeyString() == current.GetPublicKeyString() ||
                oauth.GetPublicKeyString() == previous?.GetPublicKeyString())
                throw new InvalidOperationException("Wrapping keys must be separate from OAuth keys.");
        }
    }

    internal static X509Certificate2 Load(IConfiguration section, bool decryptOnly = false)
    {
        var cert = X509CertificateLoader.LoadPkcs12FromFile(section["Path"] ??
            throw new InvalidOperationException("Certificate required."), section["Password"],
            X509KeyStorageFlags.EphemeralKeySet);
        using var rsa = cert.GetRSAPrivateKey();
        if (rsa is not { KeySize: >= 2048 } || !decryptOnly &&
            (cert.NotBefore.ToUniversalTime() > DateTime.UtcNow || cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow))
        {
            cert.Dispose();
            throw new InvalidOperationException("Invalid certificate.");
        }
        return cert;
    }

    internal static void CheckDeployment(this WebApplication app, DeploymentMetrics deployment)
    {
        var catalog = app.Services.GetRequiredService<CompromisedPasswords>();
        const string publicationKey = "PasswordCatalog:PublishedAtUtc";
        if (!app.Environment.IsProduction())
        {
            deployment.Observe(app.Services, catalog.Count > 0 && DateTimeOffset.TryParse(app.Configuration[publicationKey],
                System.Globalization.CultureInfo.InvariantCulture, out var date) ? date : null);
            return;
        }
        var published = app.Configuration.GetValue<DateTimeOffset>(publicationKey);
        var now = DateTimeOffset.UtcNow;
        if (catalog.Count < 3000 || published > now || published < now.AddDays(-90))
            throw new InvalidOperationException("A current password catalog is required.");

        deployment.Observe(app.Services, published);
        var keys = app.Services.GetRequiredService<IKeyManager>().GetAllKeys();
        if (keys.Count == 0 && !app.Configuration.GetValue<bool>("DataProtection:InitializeEmptyRing"))
            throw new InvalidOperationException("Missing production key ring.");
        // The native file repository accepts arbitrary XML filenames, including
        // keys renamed during a restore. Revocation records are separate.
        foreach (var file in Directory.EnumerateFiles(app.Configuration["DataProtection:KeysPath"]!, "*.xml"))
        {
            var root = System.Xml.Linq.XElement.Load(file);
            if (root.Name.LocalName == "key" && !root.Descendants().Any(element => element.Name.LocalName == "encryptedSecret"))
                throw new InvalidOperationException("Unprotected Data Protection key.");
        }
        foreach (var key in keys.Where(k => !k.IsRevoked))
            if (key.CreateEncryptor() == null)
                throw new InvalidOperationException("Unreadable Data Protection key.");
    }
}
