using System.Text;
using Microsoft.AspNetCore.Identity;

namespace Persistence.Identity;

internal sealed class PasswordLengthValidator : IPasswordValidator<ApplicationUser>
{
    public Task<IdentityResult> ValidateAsync(
        UserManager<ApplicationUser> manager, ApplicationUser user, string? password)
    {
        ArgumentNullException.ThrowIfNull(manager);
        // Count Unicode scalar values, not UTF-16 code units; never trim or normalize.
        var length = password?.EnumerateRunes().Count() ?? 0;
        var result = length < manager.Options.Password.RequiredLength
            ? IdentityResult.Failed(manager.ErrorDescriber.PasswordTooShort(manager.Options.Password.RequiredLength))
            : length > 128
                ? IdentityResult.Failed(new IdentityError
                {
                    Code = "PasswordTooLong",
                    Description = "Passwords must be no longer than 128 Unicode characters."
                })
                : IdentityResult.Success;
        return Task.FromResult(result);
    }
}
