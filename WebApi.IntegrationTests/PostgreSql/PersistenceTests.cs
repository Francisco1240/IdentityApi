using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class PersistenceTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task Migrations_RemoveSampleTablesAndPreserveHistory()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var applied = (await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken)).ToArray();
        Assert.Contains("20261127051136_InitialCreate", applied);
        Assert.Contains(applied, name => name.EndsWith("_RemoveSampleDomain"));
        Assert.Contains(applied, name => name.EndsWith("_AddAspNetCoreIdentity"));
        Assert.Contains(applied, name => name.EndsWith("_RequireUniqueEmail"));
        Assert.Contains(applied, name => name.EndsWith("_PendingRegistrationExpiry"));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        var count = await db.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('Country', 'Person')")
            .SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, count);
        Assert.False(await db.Users.AnyAsync(TestContext.Current.CancellationToken));
        Assert.False(await db.Roles.AnyAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cleanup_DeletesOnlyExpiredUnassociatedPreregistrations()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var cancellation = TestContext.Current.CancellationToken;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellation);
        var past = DateTimeOffset.UtcNow.AddDays(-1);
        var expired = new ApplicationUser { RegistrationExpiresAtUtc = past };
        var protectedUser = new ApplicationUser { RegistrationExpiresAtUtc = past };
        db.Users.AddRange(expired, protectedUser, new ApplicationUser(),
            new ApplicationUser { RegistrationExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) },
            new ApplicationUser { RegistrationExpiresAtUtc = past, EmailConfirmed = true },
            new ApplicationUser { RegistrationExpiresAtUtc = past, PasswordHash = "legacy" });
        db.UserClaims.Add(new() { UserId = protectedUser.Id, ClaimType = "test", ClaimValue = "value" });
        await db.SaveChangesAsync(cancellation);
        var cleanup = scope.ServiceProvider.GetRequiredService<PendingRegistrationCleanup>();
        Assert.Equal(1, await cleanup.DeleteBatchAsync(cancellation));
        Assert.False(await db.Users.AnyAsync(u => u.Id == expired.Id, cancellation));
        Assert.True(await db.UserClaims.AnyAsync(c => c.UserId == protectedUser.Id, cancellation));
        Assert.Equal(0, await cleanup.DeleteBatchAsync(cancellation));
    }

    [Fact]
    public async Task UpgradeFromRemoveSampleDomain_CreatesIdentitySchema()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var migrator = db.GetService<IMigrator>();
        try
        {
            await migrator.MigrateAsync("20261211235118_RemoveSampleDomain", TestContext.Current.CancellationToken);
            var count = await db.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public' AND table_name LIKE 'AspNet%'")
                .SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, count);
        }
        finally
        {
            await migrator.MigrateAsync(cancellationToken: CancellationToken.None);
        }
        await Migrations_RemoveSampleTablesAndPreserveHistory();
    }

    [Fact]
    public async Task UpgradeFromInitialMigration_RemovesSampleTables()
    {
        // Only the fixture-owned disposable database is used. Always restore the latest schema.
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var migrator = db.GetService<IMigrator>();
        try
        {
            await migrator.MigrateAsync("20261127051136_InitialCreate", TestContext.Current.CancellationToken);
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Country\" (\"Id\", \"Name\") VALUES ('11111111-1111-1111-1111-111111111111', 'Migration test')",
                TestContext.Current.CancellationToken);
        }
        finally
        {
            await migrator.MigrateAsync(cancellationToken: CancellationToken.None);
        }
        await Migrations_RemoveSampleTablesAndPreserveHistory();
    }
}
