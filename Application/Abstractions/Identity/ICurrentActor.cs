namespace Application.Abstractions.Identity;

public interface ICurrentActor
{
    Guid? UserId { get; }
    string? ClientId { get; }
    string? IfMatch { get; }
    bool HasPermission(string scope, bool requireRecentAuthentication);
}
