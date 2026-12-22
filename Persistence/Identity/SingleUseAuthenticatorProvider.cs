using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Persistence.Identity;

// All callers hold the user row lock until the authenticated operation commits.
internal sealed class SingleUseAuthenticatorProvider(ApplicationDbContext db, IDataProtectionProvider protection)
    : AuthenticatorTokenProvider<ApplicationUser>
{
    private static readonly System.Diagnostics.Metrics.Counter<long> Replays =
        new System.Diagnostics.Metrics.Meter("IdentityApi.Security").CreateCounter<long>("identity.security.totp.rejected_reuse");

    private sealed record Use(string Code, DateTimeOffset Until)
    {
        public override string ToString() => nameof(Use);
    }

    public override async Task<bool> ValidateAsync(string purpose, string token,
        UserManager<ApplicationUser> manager, ApplicationUser user)
    {
        if (db.Database.CurrentTransaction == null || token is not { Length: 6 } || !token.All(char.IsAsciiDigit) ||
            !await base.ValidateAsync(purpose, token, manager, user)) return false;

        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("""SELECT clock_timestamp() AS "Value" """).SingleAsync();
        if ((now - DateTimeOffset.UtcNow).Duration() > TimeSpan.FromSeconds(10))
            throw new InvalidOperationException("Database clock outside authentication tolerance.");
        var protector = protection.CreateProtector("IdentityApi.TotpUses.v1", user.Id.ToString());
        var record = await db.UserTokens.FindAsync(user.Id, "IdentityApi", "TotpUses");
        if (record == null)
        {
            record = new IdentityUserToken<Guid> { UserId = user.Id, LoginProvider = "IdentityApi", Name = "TotpUses" };
            db.UserTokens.Add(record);
        }
        var uses = record.Value == null ? new List<Use>() :
            JsonSerializer.Deserialize<List<Use>>(protector.Unprotect(record.Value))!;
        uses.RemoveAll(u => u.Until <= now);
        if (uses.Any(u => u.Code == token))
        {
            Replays.Add(1);
            return false;
        }
        // Identity accepts five 30s steps. Allow another 30s for inter-node clock differences.
        uses.Add(new Use(token, now.AddMinutes(3)));
        record.Value = protector.Protect(JsonSerializer.Serialize(uses));
        await db.SaveChangesAsync();
        return true;
    }
}
