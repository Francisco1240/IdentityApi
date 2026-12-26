using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Persistence.Identity;

public sealed class CompromisedPasswords
{
    private readonly FrozenSet<string> hashes;
    public int Count => hashes.Count;

    public CompromisedPasswords(IConfiguration configuration)
    {
        var policy = configuration.GetSection("PasswordCatalog");
        if (string.IsNullOrWhiteSpace(policy["Path"]))
        {
            hashes = FrozenSet<string>.Empty;
            return;
        }
        using var file = File.OpenRead(policy["Path"]!);
        if (file.Length is 0 or > 134217728 ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(file)), policy["Sha256"], StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid password catalog.");
        file.Position = 0;
        using var reader = new StreamReader(file);
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length != 64 || !line.All(char.IsAsciiHexDigit))
                throw new InvalidOperationException("Malformed password catalog.");
            entries.Add(line);
        }
        hashes = entries.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    public bool Contains(string password)
    {
        if (Count == 0) return false;
        var bytes = Encoding.UTF8.GetBytes(password);
        try { return hashes.Contains(Convert.ToHexString(SHA256.HashData(bytes))); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
