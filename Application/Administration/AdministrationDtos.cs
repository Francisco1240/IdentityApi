namespace Application.Administration;

public sealed record RoleDto(Guid Id, string Name);

public enum RegistrationState { Pending, Expired, Active, Inactive }

public sealed record UserSummary(Guid Id, string? Email, bool EmailConfirmed, RegistrationState State)
{
    public override string ToString() => nameof(UserSummary);
}

public sealed record UserDetails(UserSummary User, IReadOnlyList<RoleDto> Roles);
