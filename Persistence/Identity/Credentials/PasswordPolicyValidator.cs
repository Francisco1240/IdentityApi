using Application.Users;
using System.Text;
using Microsoft.AspNetCore.Identity;

namespace Persistence.Identity.Credentials;

internal sealed class PasswordPolicyValidator(CompromisedPasswords catalog) : IPasswordValidator<ApplicationUser>
{
    public Task<IdentityResult> ValidateAsync(
        UserManager<ApplicationUser> manager, ApplicationUser user, string? password)
    {
        ArgumentNullException.ThrowIfNull(manager);
        // Count Unicode scalar values, not UTF-16 code units; never trim or normalize.
        var length = password?.EnumerateRunes().Count() ?? 0;
        var result = length switch
        {
            _ when length < manager.Options.Password.RequiredLength =>
                IdentityResult.Failed(manager.ErrorDescriber.PasswordTooShort(manager.Options.Password.RequiredLength)),
            > PasswordPolicy.MaximumScalars => IdentityResult.Failed(new IdentityError
            {
                Code = "PasswordTooLong",
                Description = $"Passwords must be no longer than {PasswordPolicy.MaximumScalars} Unicode characters."
            }),
            _ when catalog.Contains(password!) => IdentityResult.Failed(new IdentityError
            {
                Code = "PasswordCompromised",
                Description = "Choose a password that is not common or compromised."
            }),
            _ => IdentityResult.Success
        };
        return Task.FromResult(result);
    }
}
