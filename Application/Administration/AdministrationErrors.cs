using Domain.Shared;

namespace Application.Administration;

public static class AdministrationErrors
{
    public static readonly Error Stale = new("Role.Stale", "The role has changed.", ErrorType.Conflict);
    public static readonly Error PreconditionRequired = new("Role.PreconditionRequired", "Role version required.", ErrorType.Conflict);
    public static readonly Error InvalidId = new("Administration.InvalidId", "A non-empty identifier is required.", ErrorType.Validation);
    public static readonly Error InvalidPage = new("Administration.InvalidPage", "Invalid page or page size.", ErrorType.Validation);
    public static readonly Error InvalidName = new("Role.InvalidName", "Invalid role name.", ErrorType.Validation);
    public static readonly Error DuplicateName = new("Role.DuplicateName", "Role name already exists.", ErrorType.Conflict);
    public static readonly Error RoleInUse = new("Role.InUse", "The role has members or claims.", ErrorType.Conflict);
    public static readonly Error InactiveUser = new("User.Inactive", "Activation is required.", ErrorType.Conflict);
    public static readonly Error RoleMissing = new("Role.NotFound", "Role not found.", ErrorType.NotFound);
    public static readonly Error UserMissing = new("User.NotFound", "User not found.", ErrorType.NotFound);
    public static readonly Error Unavailable = new("Administration.Unavailable", "Administration is temporarily unavailable.");
    public static readonly Error Failed = new("Administration.Failed", "The operation could not be completed.");
}
