namespace Application.Administration;

public sealed record RoleDto(Guid Id, string Name)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ETag { get; init; }
}

public enum RegistrationState { Pending, Expired, Active, Inactive, Suspended, Locked }

public sealed record UserSummary(Guid Id, string? Email, bool EmailConfirmed, RegistrationState State)
{
    public override string ToString() => nameof(UserSummary);
}

public sealed record UserDetails(UserSummary User, IReadOnlyList<RoleDto> Roles);
