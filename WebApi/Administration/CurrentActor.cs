using System.Security.Claims;
using Application.Abstractions.Identity;
using OpenIddict.Abstractions;

namespace WebApi.Administration;

internal sealed class CurrentActor(IHttpContextAccessor accessor, TimeProvider clock) : ICurrentActor
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;
    public Guid? UserId => Guid.TryParse(Principal?.GetClaim("sub"), out var id) ? id : null;
    public string? GrantId => Principal?.GetAuthorizationId();
    public string? TokenId => Principal?.GetTokenId();
    public string? ClientId => Principal?.GetClaim("client_id") ?? Principal?.GetPresenters().SingleOrDefault();
    public string? IfMatch => accessor.HttpContext?.Request.Headers.IfMatch.ToString();

    public bool HasPermission(string scope, bool requireRecentAuthentication)
    {
        var now = clock.GetUtcNow();
        return Principal is { Identity.IsAuthenticated: true } principal && principal.HasScope(scope) &&
            principal.GetExpirationDate() > now &&
            principal.HasClaim("amr", "mfa") && !string.IsNullOrEmpty(ClientId) &&
            long.TryParse(principal.FindFirstValue("identity_started"), out var started) &&
            started <= now.ToUnixTimeSeconds() &&
            (!requireRecentAuthentication || started > now.AddMinutes(-15).ToUnixTimeSeconds());
    }
}
