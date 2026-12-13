using Microsoft.AspNetCore.Identity;

namespace Persistence.Identity;

public sealed class ApplicationRole : IdentityRole<Guid>
{
    public ApplicationRole() => Id = Guid.NewGuid();
}
