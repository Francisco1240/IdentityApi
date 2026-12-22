using Application.Administration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Persistence;
using Persistence.Identity;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace WebApi.Authentication;

public static class Provisioning
{
    public static async Task ClientsAsync(IServiceProvider services, IConfiguration config, CancellationToken ct)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var apps = services.GetRequiredService<IOpenIddictApplicationManager>();
        var scopes = services.GetRequiredService<IOpenIddictScopeManager>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var entry in config.GetSection("Resources").GetChildren())
        {
            if (entry.Key.StartsWith("identity.", StringComparison.OrdinalIgnoreCase) || entry.Key.Any(char.IsWhiteSpace) ||
                entry.Key is "openid" or "email" or "profile" or "offline_access" ||
                string.IsNullOrWhiteSpace(entry.Value) || entry.Value == IdentityServer.Audience)
                throw new InvalidOperationException("Invalid API scope.");
            var scope = new OpenIddictScopeDescriptor { Name = entry.Key, Resources = { entry.Value } };
            if (await scopes.FindByNameAsync(entry.Key, ct) is { } existing)
            {
                var current = await scopes.GetResourcesAsync(existing, ct);
                if (current.Length != 1 || current[0] != entry.Value) throw new InvalidOperationException("Resource change requires review.");
            }
            else await scopes.CreateAsync(scope, ct);
        }
        foreach (var entry in config.GetSection("Clients").GetChildren())
        {
            var id = entry.Key;
            var kind = entry["Kind"];
            var machine = kind == "Service";
            var admin = kind == "Admin";
            var secret = entry["Secret"];
            if (kind is not ("Public" or "Web" or "Service" or "Admin") || id.Length is 0 or > 100 ||
                id.Any(char.IsControl) ||
                Guid.TryParse(id, out _) || (kind == "Public" ? secret != null : string.IsNullOrWhiteSpace(secret) || secret.Length < 32))
                throw new InvalidOperationException("Invalid client registration.");
            var app = new OpenIddictApplicationDescriptor
            {
                ClientId = id, ClientSecret = secret, ConsentType = ConsentTypes.Implicit,
                ClientType = kind == "Public" ? ClientTypes.Public : ClientTypes.Confidential,
                Permissions = { Permissions.Endpoints.Token, Permissions.Endpoints.Revocation }
            };
            if (machine)
                app.Permissions.Add(Permissions.GrantTypes.ClientCredentials);
            else
            {
                app.RedirectUris.Add(Callback(entry["RedirectUri"]));
                app.PostLogoutRedirectUris.Add(Callback(entry["LogoutUri"]));
                app.Permissions.UnionWith([Permissions.Endpoints.Authorization, Permissions.Endpoints.EndSession,
                    Permissions.GrantTypes.AuthorizationCode, Permissions.ResponseTypes.Code,
                    Permissions.Scopes.Email, Permissions.Scopes.Profile]);
                if (!admin && entry.GetValue<bool>("Refresh"))
                    app.Permissions.Add(Permissions.GrantTypes.RefreshToken);
                if (admin)
                    foreach (var permission in IdentityServer.Administrative)
                        app.Permissions.Add(Permissions.Prefixes.Scope + permission);
            }
            var resources = new HashSet<string>();
            if (admin) resources.Add(IdentityServer.Audience);
            foreach (var scope in entry.GetSection("Scopes").Get<string[]>() ?? [])
            {
                if (!machine && !admin && IdentityServer.Personal.Contains(scope))
                {
                    resources.Add(IdentityServer.Audience);
                    app.Permissions.Add(Permissions.Prefixes.Scope + scope);
                    continue;
                }
                if (admin || scope.StartsWith("identity.", StringComparison.OrdinalIgnoreCase) || config["Resources:" + scope] is null)
                    throw new InvalidOperationException("Unregistered scope.");
                resources.Add(config["Resources:" + scope]!);
                app.Permissions.Add(Permissions.Prefixes.Scope + scope);
            }
            if (resources.Count > 1 || machine && resources.Count == 0)
                throw new InvalidOperationException("Each client must target one API.");
            if (await apps.FindByClientIdAsync(id, ct) is { } previous)
            {
                if (await apps.GetClientTypeAsync(previous, ct) == app.ClientType &&
                    await apps.GetConsentTypeAsync(previous, ct) == app.ConsentType &&
                    app.Permissions.SetEquals(await apps.GetPermissionsAsync(previous, ct)) &&
                    app.RedirectUris.Select(u => u.AbsoluteUri).ToHashSet().SetEquals(await apps.GetRedirectUrisAsync(previous, ct)) &&
                    app.PostLogoutRedirectUris.Select(u => u.AbsoluteUri).ToHashSet().SetEquals(await apps.GetPostLogoutRedirectUrisAsync(previous, ct)) &&
                    (secret == null || await apps.ValidateClientSecretAsync(previous, secret, ct)))
                    continue;
                var appId = (await apps.GetIdAsync(previous, ct))!;
                await services.GetRequiredService<IOpenIddictAuthorizationManager>().RevokeByApplicationIdAsync(appId, ct);
                await services.GetRequiredService<IOpenIddictTokenManager>().RevokeByApplicationIdAsync(appId, ct);
                await apps.UpdateAsync(previous, app, ct);
            }
            else await apps.CreateAsync(app, ct);
        }
        await tx.CommitAsync(ct);
    }

    private static Uri Callback(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Fragment == "" &&
        uri.UserInfo == "" && !value.Contains('*') ? uri : throw new InvalidOperationException("Invalid client callback.");

    public static async Task RootAsync(IServiceProvider services, Guid id, CancellationToken ct)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = services.GetRequiredService<RoleManager<ApplicationRole>>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(600, 1)", ct);
        var user = await db.Users.FromSql($"""SELECT * FROM "AspNetUsers" WHERE "Id" = {id} FOR UPDATE""")
            .SingleAsync(ct);
        if (!AccountEligibility.CanSignIn(user) || !user.TwoFactorEnabled ||
            string.IsNullOrEmpty(await users.GetAuthenticatorKeyAsync(user)))
            throw new InvalidOperationException("An active MFA account is required.");
        if (await db.UserRoles.AnyAsync(m => m.RoleId == ProtectedRoles.Root, ct))
        {
            if (await db.UserRoles.AnyAsync(m => m.RoleId == ProtectedRoles.Root && m.UserId == id, ct)) return;
            throw new InvalidOperationException("Already provisioned.");
        }
        foreach (var (roleId, name) in new[] { (ProtectedRoles.Root, "Identity.Root"), (ProtectedRoles.Admin, "Identity.Admin") })
            if (!(await roles.CreateAsync(new ApplicationRole { Id = roleId, Name = name })).Succeeded)
                throw new InvalidOperationException("Protected role conflict.");
        if (!(await users.AddToRoleAsync(user, "Identity.Root")).Succeeded ||
            !(await users.UpdateSecurityStampAsync(user)).Succeeded)
            throw new InvalidOperationException("Provisioning conflict.");
        await services.GetRequiredService<SessionRevocationService>().RevokeAllAsync(user, "bootstrap", ct, rotate: false);
        db.Add(new SecurityAuditEvent { Action = "bootstrap", Client = "operator", UserId = id, RoleId = ProtectedRoles.Root });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
