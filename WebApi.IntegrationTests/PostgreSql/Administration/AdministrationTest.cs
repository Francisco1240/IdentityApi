using Application.Abstractions.Identity;
using Application.Administration;
using Mediator;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

// Exercise the real guard and transaction without an HTTP login for each store test.
public abstract class AdministrationTest(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    protected IServiceProvider Services { get; private set; } = null!;
    private readonly TestActor actor = new();

    private sealed class TestActor : ICurrentActor
    {
        public Guid? UserId { get; set; }
        public string GrantId { get; } = Guid.NewGuid().ToString();
        public string TokenId { get; } = Guid.NewGuid().ToString();
        public string ClientId => "test";
        public string? IfMatch { get; set; }
        public bool ReadRoles { get; set; } = true;
        public bool HasPermission(string scope, bool requireRecentAuthentication) =>
            scope == AdministrationScopes.ReadRoles ? ReadRoles :
            scope is AdministrationScopes.ReadUsers or AdministrationScopes.ManageRoles or AdministrationScopes.ManageMembers;
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        var ct = TestContext.Current.CancellationToken;
        Services = Api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<ICurrentActor>(actor))).Services;
        Database.VerifyHost(Services);
        using var setup = Services.CreateScope();
        var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var id = await AdministrationTests.CreateActiveAsync(setup.ServiceProvider, "admin@example.test");
        actor.UserId = id;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "AspNetUsers" SET "TwoFactorEnabled" = true WHERE "Id" = {id};
            INSERT INTO "AspNetRoles" ("Id", "Name", "NormalizedName")
                VALUES ({ProtectedRoles.Admin}, 'Identity.Admin', 'IDENTITY.ADMIN');
            INSERT INTO "AspNetUserRoles" ("UserId","RoleId") VALUES ({id},{ProtectedRoles.Admin});
            INSERT INTO "OpenIddictAuthorizations" ("Id","Subject","Status")
                VALUES ({Guid.Parse(actor.GrantId)},{id.ToString()},'valid');
            INSERT INTO "OpenIddictTokens" ("Id","AuthorizationId","Subject","Status","ExpirationDate")
                VALUES ({Guid.Parse(actor.TokenId)},{Guid.Parse(actor.GrantId)},{id.ToString()},'valid',now()+interval '1 hour');
            """, ct);
    }

    protected void RestrictToUserRead() => actor.ReadRoles = false;

    protected async Task MatchAsync(Guid role)
    {
        using var scope = Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        actor.IfMatch = (await sender.Send(new GetRoleByIdQuery(role), TestContext.Current.CancellationToken)).Value.ETag;
        Assert.NotNull(actor.IfMatch);
    }
}
