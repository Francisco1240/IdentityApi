using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

namespace Persistence.Identity;

// Identity must recover the TOTP seed to verify codes. Protect only that value and
// fail closed if the matching key ring is unavailable.
internal sealed class ProtectedAuthenticatorStore(ApplicationDbContext db, IdentityErrorDescriber errors,
    IDataProtectionProvider protection) : UserStore<ApplicationUser, ApplicationRole, ApplicationDbContext, Guid>(db, errors)
{
    private IDataProtector For(ApplicationUser user) =>
        protection.CreateProtector("IdentityApi.Authenticator.v1", user.Id.ToString());

    public override Task SetAuthenticatorKeyAsync(ApplicationUser user, string key, CancellationToken cancellationToken) =>
        base.SetAuthenticatorKeyAsync(user, For(user).Protect(key), cancellationToken);

    public override async Task<string?> GetAuthenticatorKeyAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var value = await base.GetAuthenticatorKeyAsync(user, cancellationToken);
        return value is null ? null : For(user).Unprotect(value);
    }
}
