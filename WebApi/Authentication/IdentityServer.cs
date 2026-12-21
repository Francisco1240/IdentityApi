using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Identity;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using Persistence.Identity;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace WebApi.Authentication;

internal static class IdentityServer
{
    internal const string Audience = "identity-api";
    internal const string Bearer = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
    internal const string ReadUsers = "identity.users.read", ReadRoles = "identity.roles.read",
        ManageRoles = "identity.roles.manage", ManageMembers = "identity.memberships.manage";
    internal static readonly string[] Administrative = [ReadUsers, ReadRoles, ManageRoles, ManageMembers];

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
        foreach (var name in new[] { "Account", "Admin", "Protocol", "Revocation", "Read", "Write" })
            if (config.GetValue("Limits:" + name, 1) < 1)
                throw new InvalidOperationException("OAuth rate limits must be positive.");
        var origins = config.GetSection("BrowserOrigins").Get<string[]>() ?? [];
        if (origins.Any(s => !Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != "https" ||
            s.Contains('*') || u.GetLeftPart(UriPartial.Authority) != s || u.UserInfo != ""))
            throw new InvalidOperationException("Invalid OAuth browser origin.");
        services.AddCors(o => o.AddPolicy("OAuth", p => p.WithOrigins(origins)
            .WithMethods("GET", "POST").WithHeaders("Authorization", "Content-Type")));
        services.AddRazorPages();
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
            o.Events.OnSigningIn = context =>
            {
                var identity = (System.Security.Claims.ClaimsIdentity)context.Principal!.Identity!;
                identity.SetClaim(SessionAccess.Session, Guid.NewGuid().ToString("N"));
                identity.SetClaim(SessionAccess.Started, DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    .ToString(System.Globalization.CultureInfo.InvariantCulture));
                return Task.CompletedTask;
            };
            o.ExpireTimeSpan = TimeSpan.FromMinutes(Limit("SessionMinutes", 480, 480));
        });
        services.Configure<SecurityStampValidatorOptions>(o =>
        {
            o.ValidationInterval = TimeSpan.FromMinutes(5);
            o.OnRefreshingPrincipal = context =>
            {
                foreach (var type in new[] { SessionAccess.Session, SessionAccess.Started, "amr" })
                    context.NewPrincipal!.SetClaim(type, context.CurrentPrincipal!.FindFirst(type)?.Value);
                return Task.CompletedTask;
            };
        });
        services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.Always);
        services.AddOpenIddict().AddServer(o =>
        {
            o.SetIssuer(issuer).SetAuthorizationEndpointUris("connect/authorize")
                .SetTokenEndpointUris("connect/token").SetUserInfoEndpointUris("connect/userinfo")
                .SetRevocationEndpointUris("connect/revocation").SetEndSessionEndpointUris("connect/endsession")
                .AllowClientCredentialsFlow().AllowAuthorizationCodeFlow().RequireProofKeyForCodeExchange()
                .AllowRefreshTokenFlow().DisableSlidingRefreshTokenExpiration().SetRefreshTokenReuseLeeway(null)
                .SetAuthorizationCodeLifetime(TimeSpan.FromMinutes(Limit("CodeMinutes", 2, 5)))
                .SetAccessTokenLifetime(TimeSpan.FromMinutes(Limit("AccessMinutes", 5, 15)))
                .SetIdentityTokenLifetime(TimeSpan.FromMinutes(Limit("IdMinutes", 5, 15)))
                .SetRefreshTokenLifetime(TimeSpan.FromDays(Limit("RefreshDays", 7, 30)))
                .DisableAccessTokenEncryption().RegisterScopes([Scopes.Email, Scopes.Profile, .. Administrative]);
            o.Configure(options => options.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain));
            if (development && config.GetValue<bool>("DevelopmentCertificates"))
                o.AddDevelopmentSigningCertificate().AddDevelopmentEncryptionCertificate();
            else
            {
                var signing = Load("Signing");
                var encryption = Load("Encryption");
                if (signing.GetPublicKeyString() == encryption.GetPublicKeyString())
                    throw new InvalidOperationException("OAuth keys must be distinct.");
                o.AddSigningCertificate(signing).AddEncryptionCertificate(encryption);
                if (config["PreviousSigning:Path"] is not null) o.AddSigningCertificate(Load("PreviousSigning"));
                if (config["PreviousEncryption:Path"] is not null) o.AddEncryptionCertificate(Load("PreviousEncryption"));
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
            foreach (var scope in Administrative)
                options.AddPolicy(scope, policy => policy.AddAuthenticationSchemes(Bearer)
                    .RequireAuthenticatedUser().RequireAssertion(c => c.User.HasScope(scope)));
        });

        X509Certificate2 Load(string name)
        {
            var cert = X509CertificateLoader.LoadPkcs12FromFile(config[name + ":Path"] ??
                throw new InvalidOperationException("OAuth certificate required."), config[name + ":Password"],
                X509KeyStorageFlags.EphemeralKeySet);
            if (!cert.HasPrivateKey || cert.NotBefore.ToUniversalTime() > DateTime.UtcNow ||
                cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
                throw new InvalidOperationException("Invalid OAuth certificate.");
            return cert;
        }
    }
}
