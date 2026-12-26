using System.Security.Cryptography;
using System.Text.Json;
using Application.Abstractions.Identity;
using Microsoft.AspNetCore.DataProtection;

namespace Persistence.Identity.Mfa;

internal sealed record MfaSetup(Guid Id, string Stamp, string? Session, string Key)
{
    public override string ToString() => nameof(MfaSetup);

    // Preserve purpose strings and payloads for challenges issued before a rolling update.
    private static ITimeLimitedDataProtector Protector(IDataProtectionProvider provider, MfaOperation operation) =>
        provider.CreateProtector("IdentityApi.Mfa.Setup.v2", operation switch
        {
            MfaOperation.Enroll => "mfa",
            MfaOperation.Replace => "replace",
            MfaOperation.Recover => "recover",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        }).ToTimeLimitedDataProtector();

    internal string Protect(IDataProtectionProvider provider, MfaOperation operation, TimeSpan lifetime) =>
        Protector(provider, operation).Protect(JsonSerializer.Serialize(this), lifetime);

    internal static MfaSetup? Read(IDataProtectionProvider provider, MfaOperation operation, string proof)
    {
        try { return JsonSerializer.Deserialize<MfaSetup>(Protector(provider, operation).Unprotect(proof)); }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }
}
