using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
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
    ApplicationDbContext db, SessionRevocationService revocations,
    IDataProtectionProvider protection, IAntiforgery antiforgery) : Controller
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
        if (app is null || await apps.GetConsentTypeAsync(app, ct) != ConsentTypes.Implicit)
            return Reject(Errors.ConsentRequired);

        var admin = request.GetScopes().Any(IdentityServer.Administrative.Contains);
        if (request.HasScope(Scopes.OfflineAccess) && (admin ||
            !await apps.HasPermissionAsync(app, Permissions.GrantTypes.RefreshToken, ct)))
            return Reject(Errors.InvalidScope);

        var decision = Request.HasFormContentType && (await Request.ReadFormAsync(ct)).ContainsKey("decision");
        var consent = request.HasScope(Scopes.OfflineAccess) || request.HasPromptValue(PromptValues.Consent);
        if (decision && !consent) return Reject(Errors.AccessDenied);
        if (user is null || cookie is null || request.HasPromptValue(PromptValues.Login) ||
            !long.TryParse(cookie!.FindFirstValue(SessionAccess.Started), out var start) ||
            request.MaxAge is long age && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - start >= age)
        {
            if (decision || request.HasPromptValue(PromptValues.None)) return Reject(Errors.LoginRequired);
            var parameters = Request.HasFormContentType
                ? (IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>>)await Request.ReadFormAsync(ct)
                : Request.Query;
            var target = QueryHelpers.AddQueryString("/connect/authorize",
                parameters.Where(p => p.Key is not ("prompt" or "max_age" or "proof" or "__RequestVerificationToken")));
            if (request.HasPromptValue(PromptValues.Consent))
                target = QueryHelpers.AddQueryString(target, "prompt", PromptValues.Consent);
            return RedirectToPage("/Account/Login", new { returnUrl = target });
        }
        if (admin && !await sessions.CanAdministerAsync(user, cookie, true, ct)) return Reject(Errors.AccessDenied);

        var session = cookie.FindFirstValue(SessionAccess.Session);
        if (session is null) return Reject(Errors.LoginRequired);
        if (consent)
        {
            if (request.HasPromptValue(PromptValues.None)) return Reject(Errors.ConsentRequired);
            var result = await ConsentAsync(request, session, decision);
            if (result != null) return result;
        }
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

    private async Task<IActionResult?> ConsentAsync(OpenIddictRequest request, string session, bool decision)
    {
        var parameters = request.GetParameters()
            .Where(p => p.Key is not ("decision" or "proof" or "__RequestVerificationToken"))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToDictionary(p => p.Key, p => (string?)p.Value ?? "");
        var binding = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parameters)));
        var protector = protection.CreateProtector("IdentityApi.Consent.v1", session).ToTimeLimitedDataProtector();
        if (decision)
        {
            if (Request.Form["decision"] != "allow" || !await antiforgery.IsRequestValidAsync(HttpContext))
                return Reject(Errors.AccessDenied);
            try
            {
                if (protector.Unprotect(Request.Form["proof"].ToString()) == binding) return null;
            }
            catch (CryptographicException) { }
            return Reject(Errors.AccessDenied);
        }
        ViewData["Proof"] = protector.Protect(binding, TimeSpan.FromMinutes(5));
        return View("~/Views/Consent.cshtml", parameters);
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
        var granted = principal.GetScopes();
        var administrative = granted.Any(IdentityServer.Administrative.Contains);
        var personal = granted.Any(IdentityServer.Personal.Contains);
        if (administrative && personal) return Reject(Errors.InvalidScope);

        // A narrower refresh can drop the last API scope. Keep the resource from
        // the protected grant and reject conflicting or legacy mixed audiences.
        var audiences = new HashSet<string>(StringComparer.Ordinal);
        if (user != null && (Protocol.IsAuthorizationCodeGrantType() || Protocol.IsRefreshTokenGrantType()))
        {
            var original = principal.GetResources();
            if (original.Length != 1) return Reject(Errors.InvalidGrant);
            audiences.Add(original[0]);
        }
        await foreach (var resource in scopes.ListResourcesAsync(granted, ct))
            audiences.Add(resource);
        if (user is not null)
        {
            if (administrative || personal || audiences.Count == 0)
                audiences.Add(IdentityServer.Audience);
            principal.SetClaim(Claims.Email, principal.HasScope(Scopes.Email) ? user.Email : null);
            principal.SetClaim(Claims.EmailVerified, principal.HasScope(Scopes.Email) ? user.EmailConfirmed : (bool?)null);
        }
        if (audiences.Count != 1) return Reject(Errors.InvalidScope);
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
