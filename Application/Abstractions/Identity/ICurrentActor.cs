namespace Application.Abstractions.Identity;

public interface ICurrentActor
{
    Guid? UserId { get; }
    string? GrantId { get; }
    string? TokenId { get; }
    string? ClientId { get; }
    string? IfMatch { get; }
    bool HasPermission(string scope, bool requireRecentAuthentication);
}
