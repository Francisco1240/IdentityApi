using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Identity;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using Microsoft.AspNetCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.Server;
using Persistence;
using Persistence.Identity;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace WebApi.Authentication;

internal static class IdentityServer
{
    internal static readonly object Issuance = new();

    private static async ValueTask CommitIssuanceAsync(OpenIddictServerTransaction transaction, string? error)
    {
        var http = transaction.GetHttpRequest()!.HttpContext;
        if (error == null && http.Items.Remove(Issuance, out var value) && value is IDbContextTransaction tx)
            await tx.CommitAsync(http.RequestAborted);
    }

    internal const string Audience = "identity-api";
    internal const string Bearer = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
    internal const string ReadUsers = "identity.users.read", ReadRoles = "identity.roles.read",
        ManageRoles = "identity.roles.manage", ManageMembers = "identity.memberships.manage";
    internal const string Suspend = "identity.users.suspend", Unlock = "identity.users.unlock",
        RevokeSessions = "identity.users.sessions.revoke", AccountRead = "identity.account.read",
        SessionsRead = "identity.sessions.read", SessionsManage = "identity.sessions.manage";
    internal static readonly string[] Administrative = [ReadUsers, ReadRoles, ManageRoles, ManageMembers, Suspend, Unlock, RevokeSessions];
    internal static readonly string[] Personal = [AccountRead, SessionsRead, SessionsManage];

    internal static void AddIdentityServer(this IServiceCollection services, IConfiguration config, bool development)
    {
        var issuer = new Uri(config["Issuer"] ?? throw new InvalidOperationException("OAuth issuer required."));
        if (!issuer.IsAbsoluteUri || issuer.Scheme != "https" || issuer.PathAndQuery != "/" || issuer.Fragment != "" || issuer.UserInfo != "")
            throw new InvalidOperationException("Expected an HTTPS issuer origin.");
        int Limit(string key, int fallback, int max)
        {
            var value = config.GetValue(key, fallback);
            return value > 0 && value <= max ? value : throw new InvalidOperationException("Invalid OAuth lifetime.");
        }
        Limit("ReauthenticationMinutes", 5, 5);
        foreach (var name in new[] { "Account", "Recovery", "MfaRecovery", "Admin", "Protocol", "Revocation", "Read", "Write" })
            if (config.GetValue("Limits:" + name, 1) < 1)
                throw new InvalidOperationException("OAuth rate limits must be positive.");
        var origins = config.GetSection("BrowserOrigins").Get<string[]>() ?? [];
        if (origins.Any(s => !Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != "https" ||
            s.Contains('*') || u.GetLeftPart(UriPartial.Authority) != s || u.UserInfo != ""))
            throw new InvalidOperationException("Invalid OAuth browser origin.");
        services.AddCors(o => o.AddPolicy("OAuth", p => p.WithOrigins(origins)
            .WithMethods("GET", "POST").WithHeaders("Authorization", "Content-Type")));
        services.AddRazorPages(options =>
        {
            foreach (var route in new[] { "replace", "recover", "disable", "recovery-codes" })
                options.Conventions.AddPageRoute("/Account/Mfa", "/account/mfa/" + route);
            foreach (var route in new[] { "change-password", "forgot-password", "reset-password", "change-email", "confirm-email-change" })
                options.Conventions.AddPageRoute("/Account/Credentials", "/account/" + route);
        });
        services.AddHttpContextAccessor();
        services.AddSingleton<WebApi.Administration.ActorLimit>();
        services.AddScoped<Application.Abstractions.Identity.ICurrentActor, WebApi.Administration.CurrentActor>();
        new IdentityBuilder(typeof(ApplicationUser), typeof(ApplicationRole), services).AddSignInManager();
        services.Configure<IdentityOptions>(o =>
        {
            o.Lockout.AllowedForNewUsers = true;
            o.Lockout.MaxFailedAccessAttempts = Limit("FailedAttempts", 5, 10);
            o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(Limit("LockoutMinutes", 15, 60));
        });
        services.AddAuthentication().AddIdentityCookies();
        services.Configure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(
            IdentityConstants.TwoFactorUserIdScheme, o =>
            {
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.Name = "__Host-IdentityApi.Mfa";
                o.Events.OnSigningIn = async c =>
                {
                    var manager = c.HttpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
                    var user = await manager.FindByIdAsync(c.Principal!.Identity!.Name!);
                    c.Principal.SetClaim(SessionAccess.Stamp, user!.SecurityStamp);
                };
                o.Cookie.Path = "/";
            });
        services.ConfigureApplicationCookie(o =>
        {
            o.Cookie.Name = "__Host-IdentityApi";
            o.Cookie.Path = "/";
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.SlidingExpiration = false;
            o.Events.OnValidatePrincipal = async c =>
            {
                if (await c.HttpContext.RequestServices.GetRequiredService<SessionAccess>().CurrentAsync(c.Principal!) is null)
                    c.RejectPrincipal();
            };
            o.Events.OnSigningIn = async context =>
            {
                var identity = (System.Security.Claims.ClaimsIdentity)context.Principal!.Identity!;
                var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
                var now = DateTimeOffset.UtcNow;
                var session = new UserSession
                {
                    UserId = Guid.Parse(identity.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value),
                    AuthenticatedAtUtc = now, ExpiresAtUtc = context.Properties.ExpiresUtc ?? now + o.ExpireTimeSpan,
                    AuthenticationMethod = identity.HasClaim("amr", "mfa") ? "mfa" : "pwd"
                };
                db.Add(session);
                await db.SaveChangesAsync(context.HttpContext.RequestAborted);
                identity.SetClaim(SessionAccess.Session, session.Id.ToString("N"));
                identity.SetClaim(SessionAccess.Started, now.ToUnixTimeSeconds()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture));
            };
            o.ExpireTimeSpan = TimeSpan.FromMinutes(Limit("SessionMinutes", 480, 480));
        });
        services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.Always);
        services.AddOpenIddict().AddServer(o =>
        {
            o.AddEventHandler<OpenIddictServerEvents.ApplyAuthorizationResponseContext>(handler => handler
                .SetOrder(int.MinValue + 100).UseInlineHandler(c => CommitIssuanceAsync(c.Transaction, c.Error)));
            o.AddEventHandler<OpenIddictServerEvents.ApplyTokenResponseContext>(handler => handler
                .SetOrder(int.MinValue + 100).UseInlineHandler(c => CommitIssuanceAsync(c.Transaction, c.Error)));
            o.SetIssuer(issuer).SetAuthorizationEndpointUris("connect/authorize")
                .SetTokenEndpointUris("connect/token").SetUserInfoEndpointUris("connect/userinfo")
                .SetRevocationEndpointUris("connect/revocation").SetEndSessionEndpointUris("connect/endsession")
                .AllowClientCredentialsFlow().AllowAuthorizationCodeFlow().RequireProofKeyForCodeExchange()
                .AllowRefreshTokenFlow().DisableSlidingRefreshTokenExpiration().SetRefreshTokenReuseLeeway(null)
                .SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(Limit("CodeMinutes", 2, 5)))
                .SetAccessTokenLifetime(TimeSpan.FromMinutes(Limit("AccessMinutes", 5, 15)))
                .SetIdentityTokenLifetime(TimeSpan.FromMinutes(Limit("IdMinutes", 5, 15)))
                .SetRefreshTokenLifetime(TimeSpan.FromDays(Limit("RefreshDays", 7, 30)))
                .DisableAccessTokenEncryption().RegisterScopes([Scopes.Email, Scopes.Profile, .. Administrative, .. Personal]);
            o.Configure(options => options.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
            if (development && config.GetValue<bool>("DevelopmentCertificates"))
                o.AddDevelopmentSigningCertificate().AddDevelopmentEncryptionCertificate();
            else
            {
                var signing = Load("Signing");
                var encryption = Load("Encryption");
                var keys = new HashSet<string> { signing.GetPublicKeyString(), encryption.GetPublicKeyString() };
                if (keys.Count != 2) throw new InvalidOperationException("OAuth keys must be distinct.");
                o.AddSigningCertificate(signing).AddEncryptionCertificate(encryption);
                foreach (var name in new[] { "PreviousSigning", "PreviousEncryption" })
                {
                    if (config[name + ":Path"] is null) continue;
                    var previous = Load(name);
                    var current = name == "PreviousSigning" ? signing : encryption;
                    if (!keys.Add(previous.GetPublicKeyString()) || previous.NotAfter >= current.NotAfter)
                        throw new InvalidOperationException("Ambiguous OAuth key rotation.");
                    if (name == "PreviousSigning") o.AddSigningCertificate(previous);
                    else o.AddEncryptionCertificate(previous);
                }
            }
            o.UseAspNetCore().EnableAuthorizationEndpointPassthrough().EnableTokenEndpointPassthrough()
                .EnableUserInfoEndpointPassthrough().EnableEndSessionEndpointPassthrough();
        }).AddValidation(o =>
        {
            o.UseLocalServer();
            o.AddAudiences(Audience);
            o.EnableTokenEntryValidation();
            o.EnableAuthorizationEntryValidation();
            o.UseAspNetCore();
        });
        services.AddHostedService<GrantCleanup>();
        services.AddScoped<SessionAccess>();
        services.AddAuthorization(options =>
        {
            foreach (var scope in Administrative.Concat(Personal))
                options.AddPolicy(scope, policy => policy.AddAuthenticationSchemes(Bearer)
                    .RequireAuthenticatedUser().RequireAssertion(c => c.User.HasScope(scope)));
        });

        X509Certificate2 Load(string name) => DeploymentSecurity.Load(config.GetSection(name));
    }
}
