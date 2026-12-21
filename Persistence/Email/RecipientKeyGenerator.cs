using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Persistence.Email;

public sealed class RecipientKeyGenerator(ILookupNormalizer normalizer, IOptions<ConfirmationEmailPolicyOptions> options)
{
    public byte[] Generate(string email)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        var normalized = normalizer.NormalizeEmail(email.Trim());
        ArgumentException.ThrowIfNullOrWhiteSpace(normalized);

        return Hash(normalized);
    }

    internal byte[] Version(string stamp) => Hash("IdentityApi.CredentialVersion.v1\0" + stamp);

    private byte[] Hash(string normalized)
    {
        var key = Convert.FromBase64String(options.Value.RecipientHashKey);
        try
        {
            return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(normalized));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
