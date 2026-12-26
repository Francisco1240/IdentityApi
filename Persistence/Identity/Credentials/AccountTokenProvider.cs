using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace Persistence.Identity.Credentials;

internal sealed class AccountTokenProvider(IDataProtectionProvider dataProtection,
    ILogger<DataProtectorTokenProvider<ApplicationUser>> logger)
    : DataProtectorTokenProvider<ApplicationUser>(dataProtection,
        Microsoft.Extensions.Options.Options.Create(new DataProtectionTokenProviderOptions { Name = NameId, TokenLifespan = TimeSpan.FromMinutes(30) }), logger)
{
    internal const string NameId = "IdentityApi.Account.v1";
}
