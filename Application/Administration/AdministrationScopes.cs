namespace Application.Administration;

public static class AdministrationScopes
{
    public const string ReadUsers = "identity.users.read";
    public const string ReadRoles = "identity.roles.read";
    public const string ManageRoles = "identity.roles.manage";
    public const string ManageMembers = "identity.memberships.manage";
    public const string Suspend = "identity.users.suspend";
    public const string Unlock = "identity.users.unlock";
    public const string RevokeSessions = "identity.users.sessions.revoke";
}
