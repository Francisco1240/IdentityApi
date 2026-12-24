namespace Persistence.Identity;

public static class AccountEligibility
{
    public static bool Activated(ApplicationUser user) =>
        user.EmailConfirmed && user.RegistrationExpiresAtUtc is null &&
        !string.IsNullOrEmpty(user.PasswordHash) && !string.IsNullOrEmpty(user.Email);

    public static bool Active(ApplicationUser user) => Activated(user) && user.SuspendedAtUtc is null;

    public static bool CanAdminister(ApplicationUser user) => user.TwoFactorEnabled && CanSignIn(user);

    public static bool CanSignIn(ApplicationUser user) =>
        Active(user) && !(user.LockoutEnabled && user.LockoutEnd > DateTimeOffset.UtcNow);
}
