using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Persistence;
using Persistence.Email;
using Persistence.Identity;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class PersistenceTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    [Fact]
    public async Task Migrations_RemoveSampleTablesAndPreserveHistory()
    {
        using var scope = Api.Services.CreateScope();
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
        using var scope = Api.Services.CreateScope();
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
    public async Task AttemptMigration_PreservesReservedJobAndHistorySurvivesAccountDeletion()
    {
        using var scope = Api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var migrator = db.GetService<IMigrator>();
        var token = TestContext.Current.CancellationToken;
        var jobId = Guid.NewGuid();
        var lockId = Guid.NewGuid();
        var user = new ApplicationUser { Email = $"attempt-{Guid.NewGuid():N}@example.test" };
        try
        {
            await migrator.MigrateAsync("20261218192645_AddConfirmationEmailJobReservations", token);
            // Seed the historical schema without asking the current model for newer columns.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AspNetUsers"
                    ("Id","Email","EmailConfirmed","PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount")
                VALUES ({user.Id},{user.Email},false,false,false,true,0);
                INSERT INTO "ConfirmationEmailJobs"
                    ("Id", "UserId", "CreatedAtUtc", "RegistrationExpiresAtUtc", "Status", "LockId", "LockedUntilUtc")
                VALUES ({jobId}, {user.Id}, now() - interval '1 hour', now() + interval '1 day',
                        1, {lockId}, now() + interval '90 seconds')
                """, token);
            await migrator.MigrateAsync(cancellationToken: token);
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT ("AttemptCount" = 0 AND "NextAttemptAtUtc" = "CreatedAtUtc"
                    AND "Status" = 1 AND "LockId" = {lockId}) AS "Value"
                FROM "ConfirmationEmailJobs" WHERE "Id" = {jobId}
                """).SingleAsync(token));

            await using var tx = await db.Database.BeginTransactionAsync(token);
            var recipient = scope.ServiceProvider.GetRequiredService<RecipientKeyGenerator>().Generate(user.Email!);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "ConfirmationEmailAttempts" ("Id", "JobId", "RecipientKey", "StartedAtUtc")
                VALUES ({lockId}, {jobId}, {recipient}, now())
                """, token);
            Assert.Equal(1, await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(token));
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT (NOT EXISTS (SELECT FROM "ConfirmationEmailJobs" WHERE "Id" = {jobId})
                    AND EXISTS (SELECT FROM "ConfirmationEmailAttempts"
                        WHERE "Id" = {lockId} AND "JobId" = {jobId} AND "RecipientKey" = {recipient})) AS "Value"
                """).SingleAsync(token));
            await tx.RollbackAsync(token);
        }
        finally
        {
            await migrator.MigrateAsync(cancellationToken: CancellationToken.None);
            await db.Users.Where(u => u.Id == user.Id).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task UpgradeFromRemoveSampleDomain_CreatesIdentitySchema()
    {
        using var scope = Api.Services.CreateScope();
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
        using var scope = Api.Services.CreateScope();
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
