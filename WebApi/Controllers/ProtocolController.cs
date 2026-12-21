using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using Persistence;
using Microsoft.EntityFrameworkCore;
using Persistence.Identity;
using WebApi.Authentication;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace WebApi.Controllers;

[ApiExplorerSettings(IgnoreApi = true)]
public sealed class ProtocolController(UserManager<ApplicationUser> users, IOpenIddictApplicationManager apps,
    IOpenIddictAuthorizationManager grants, IOpenIddictScopeManager scopes, SessionAccess sessions,
    ApplicationDbContext db, SessionRevocationService revocations) : Controller
{
    private const string Server = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;
    private OpenIddictRequest Protocol => HttpContext.GetOpenIddictServerRequest()!;
    private ForbidResult Reject(string code) => Forbid(new AuthenticationProperties(new Dictionary<string, string?>
    {
        [OpenIddictServerAspNetCoreConstants.Properties.Error] = code
    }), Server);

    [HttpGet("~/connect/authorize"), HttpPost("~/connect/authorize")]
    public async Task<IActionResult> AuthorizeClient(CancellationToken ct)
    {
        var request = Protocol;
        var cookie = (await HttpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme)).Principal;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = cookie is null ? null : await sessions.LockCurrentAsync(cookie, ct);
        var app = await apps.FindByClientIdAsync(request.ClientId!, ct);
        if (app is null || await apps.GetConsentTypeAsync(app, ct) != ConsentTypes.Implicit ||
            request.HasPromptValue(PromptValues.Consent))
            return Reject(Errors.ConsentRequired);

        var admin = request.GetScopes().Any(IdentityServer.Administrative.Contains);
        if (request.HasScope(Scopes.OfflineAccess) && (admin ||
            !await apps.HasPermissionAsync(app, Permissions.GrantTypes.RefreshToken, ct)))
            return Reject(Errors.InvalidScope);

        if (user is null || cookie is null || request.HasPromptValue(PromptValues.Login) ||
            !long.TryParse(cookie!.FindFirstValue(SessionAccess.Started), out var start) ||
            request.MaxAge is long age && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - start >= age)
        {
            if (request.HasPromptValue(PromptValues.None)) return Reject(Errors.LoginRequired);
            var parameters = Request.HasFormContentType
                ? (IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>>)await Request.ReadFormAsync(ct)
                : Request.Query;
            var target = QueryHelpers.AddQueryString("/connect/authorize",
                parameters.Where(p => p.Key is not ("prompt" or "max_age")));
            return RedirectToPage("/Account/Login", new { returnUrl = target });
        }
        if (admin && !await sessions.CanAdministerAsync(user, cookie, true, ct)) return Reject(Errors.AccessDenied);

        var session = cookie.FindFirstValue(SessionAccess.Session);
        if (session is null) return Reject(Errors.LoginRequired);
        var subject = user.Id.ToString();
        var descriptor = new OpenIddictAuthorizationDescriptor
        {
            ApplicationId = await apps.GetIdAsync(app, ct), Subject = subject, Type = AuthorizationTypes.AdHoc,
            Status = Statuses.Valid, Properties = { [SessionAccess.Session] = JsonSerializer.SerializeToElement(session) }
        };
        descriptor.Scopes.UnionWith(request.GetScopes());
        var grant = await grants.CreateAsync(descriptor, ct);
        var identity = NewIdentity(subject);
        identity.SetClaim(SessionAccess.Stamp, user.SecurityStamp);
        identity.SetClaim(Claims.AuthenticationTime, start);
        identity.SetClaim(SessionAccess.Started, start.ToString(System.Globalization.CultureInfo.InvariantCulture));
        identity.SetClaim("amr", cookie.HasClaim("amr", "mfa") ? "mfa" : "pwd");
        var principal = new ClaimsPrincipal(identity);
        principal.SetAuthorizationId(await grants.GetIdAsync(grant, ct));
        principal.SetScopes(request.GetScopes());
        return await IssueAsync(principal, user, ct);
    }

    [HttpPost("~/connect/token")]
    public async Task<IActionResult> Exchange(CancellationToken ct)
    {
        var request = Protocol;
        if (request.IsClientCredentialsGrantType())
        {
            if (request.GetScopes().Length == 0 || request.GetScopes().Any(s =>
                s is "openid" or "email" or "profile" or "offline_access" ||
                IdentityServer.Administrative.Contains(s) || IdentityServer.Personal.Contains(s)))
                return Reject(Errors.InvalidScope);
            var service = new ClaimsPrincipal(NewIdentity("client:" + request.ClientId));
            service.SetScopes(request.GetScopes());
            return await IssueAsync(service, null, ct);
        }

        var principal = (await HttpContext.AuthenticateAsync(Server)).Principal;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!Guid.TryParse(principal?.GetClaim(Claims.Subject), out var id) ||
            await revocations.LockAsync(id, ct) is not { } user ||
            !await revocations.ValidTokenAsync(id, principal!.GetAuthorizationId(), principal.GetTokenId(), ct) ||
            !AccountEligibility.CanSignIn(user) || user.SecurityStamp is null ||
            user.SecurityStamp != principal.GetClaim(SessionAccess.Stamp))
            return Reject(Errors.InvalidGrant);

        var app = await apps.FindByClientIdAsync(request.ClientId!, ct);
        if (app is null) return Reject(Errors.InvalidGrant);
        foreach (var scope in principal.GetScopes())
            if (scope is not (Scopes.OpenId or Scopes.OfflineAccess) &&
                !await apps.HasPermissionAsync(app, Permissions.Prefixes.Scope + scope, ct))
                return Reject(Errors.InvalidGrant);
        if (principal.GetScopes().Any(IdentityServer.Administrative.Contains) &&
            (request.IsRefreshTokenGrantType() || !await sessions.CanAdministerAsync(user, principal, true, ct)))
            return Reject(Errors.InvalidGrant);
        if (request.IsRefreshTokenGrantType() && request.GetScopes().Length != 0)
            principal.SetScopes(principal.GetScopes().Intersect(request.GetScopes()));
        return await IssueAsync(principal, user, ct);
    }

    private static ClaimsIdentity NewIdentity(string subject)
    {
        var identity = new ClaimsIdentity("OpenIddict", Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, subject);
        return identity;
    }

    private async Task<IActionResult> IssueAsync(ClaimsPrincipal principal, ApplicationUser? user, CancellationToken ct)
    {
        var audiences = new HashSet<string>();
        await foreach (var resource in scopes.ListResourcesAsync(principal.GetScopes(), ct))
            audiences.Add(resource);
        if (user is not null)
        {
            if (principal.GetScopes().Any(IdentityServer.Administrative.Contains) ||
                principal.GetScopes().Any(IdentityServer.Personal.Contains) || audiences.Count == 0)
                audiences.Add(IdentityServer.Audience);
            principal.SetClaim(Claims.Email, principal.HasScope(Scopes.Email) ? user.Email : null);
            principal.SetClaim(Claims.EmailVerified, principal.HasScope(Scopes.Email) ? user.EmailConfirmed : (bool?)null);
        }
        if (audiences.Count == 0) return Reject(Errors.InvalidScope);
        principal.SetResources(audiences);
        principal.SetDestinations(claim => claim.Type switch
        {
            Claims.Email or Claims.EmailVerified or Claims.AuthenticationTime => [Destinations.IdentityToken],
            "amr" => [Destinations.AccessToken, Destinations.IdentityToken],
            SessionAccess.Started => [Destinations.AccessToken],
            Claims.Subject => [Destinations.AccessToken, Destinations.IdentityToken],
            _ => []
        });
        if (user is null) return SignIn(principal, Server);
        // Execute the native handler now, while the account is still locked. Its response
        // event commits the token entries before any code, redirect or token leaves the server.
        HttpContext.Items[IdentityServer.Issuance] = db.Database.CurrentTransaction!;
        await HttpContext.SignInAsync(Server, principal);
        return new EmptyResult();
    }

    [HttpGet("~/connect/userinfo"), HttpPost("~/connect/userinfo")]
    public async Task<IActionResult> UserInfo()
    {
        var principal = (await HttpContext.AuthenticateAsync(Server)).Principal;
        if (principal is null || !principal.HasScope(Scopes.OpenId) ||
            principal.GetClaim(Claims.Subject) is not string id || !Guid.TryParse(id, out _) ||
            await users.FindByIdAsync(id) is not { } user || !AccountEligibility.CanSignIn(user))
            return Challenge(Server);
        var data = new Dictionary<string, object?> { [Claims.Subject] = id };
        if (principal.HasScope(Scopes.Email))
        {
            data[Claims.Email] = user.Email;
            data[Claims.EmailVerified] = user.EmailConfirmed;
        }
        return Ok(data);
    }

    [HttpGet("~/connect/endsession")]
    public IActionResult ConfirmLogout() => View("~/Views/Logout.cshtml");

    [HttpPost("~/connect/endsession"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        await sessions.EndAsync(HttpContext, ct);
        return SignOut(new AuthenticationProperties { RedirectUri = "/account/login" }, Server);
    }
}
