using Microsoft.AspNetCore.Identity;

namespace Persistence.Identity;

public sealed class ApplicationUser : IdentityUser<Guid>
{
    public DateTimeOffset? RegistrationExpiresAtUtc { get; set; }

    public DateTimeOffset? SuspendedAtUtc { get; set; }

    public ApplicationUser() => Id = Guid.NewGuid();
}
