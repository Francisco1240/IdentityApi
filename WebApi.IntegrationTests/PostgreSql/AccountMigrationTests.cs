using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Persistence;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class AccountMigrationTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    [Fact]
    public async Task Audit_HistoryAndUntransferredObligationsAreImmutable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = Api.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Add(new Persistence.Identity.SecurityAuditEvent
        {
            Action = "test", Client = "test", UserId = Guid.NewGuid(),
            PendingNotification = Application.Abstractions.Email.EmailPurpose.PasswordChanged, ProtectedRecipient = "synthetic"
        });
        await db.SaveChangesAsync(ct);
        var report = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "ReviewRestoredSecurity.sql"), ct);
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using (var command = new NpgsqlCommand(report, connection))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(1L, reader["outstanding_notices"]);
            Assert.Equal(0L, reader["eligible_roots"]);
            Assert.False(await reader.ReadAsync(ct));
        }
        foreach (var sql in new[]
        {
            """UPDATE "SecurityAuditEvents" SET "Action" = 'changed'""",
            """UPDATE "SecurityAuditEvents" SET "PendingNotification" = NULL, "ProtectedRecipient" = NULL""",
            """DELETE FROM "SecurityAuditEvents" """
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql, ct));
            Assert.Equal("42501", error.SqlState);
        }
    }

    [Fact]
    public async Task Upgrade_PreservesCredentialsActivationQueueAndQuotas_AndExpiresLegacyUserGrants()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = Api.Services.CreateScope();
        var source = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        // An isolated schema on the owned disposable container. Never select public as a fallback.
        await source.Database.ExecuteSqlRawAsync("CREATE SCHEMA upgrade_test", ct);
        var connection = new NpgsqlConnectionStringBuilder(source.Database.GetConnectionString()) { SearchPath = "upgrade_test" };
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connection.ConnectionString).Options, NullLogger<ApplicationDbContext>.Instance);
        await db.GetService<IMigrator>().MigrateAsync("20261221042324_OpenIddictAndSecurityAudit", ct);
        var id = Guid.NewGuid();
        var pending = Guid.NewGuid();
        var job = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AspNetUsers" ("Id","EmailConfirmed","PhoneNumberConfirmed","TwoFactorEnabled",
                "LockoutEnabled","AccessFailedCount","PasswordHash","RegistrationExpiresAtUtc") VALUES
                ({id},true,false,true,true,0,'synthetic',NULL), ({pending},false,false,false,true,0,NULL,now()+interval '1 hour');
            INSERT INTO "ConfirmationEmailJobs" ("Id","UserId","RegistrationExpiresAtUtc","CreatedAtUtc","NextAttemptAtUtc","Status")
                VALUES ({job},{pending},now()+interval '1 hour',now(),now(),0);
            INSERT INTO "ConfirmationEmailAttempts" ("Id","JobId","RecipientKey","StartedAtUtc")
                VALUES ({Guid.NewGuid()},{job},{new byte[32]},now());
            INSERT INTO "OpenIddictAuthorizations" ("Id","Subject","Status")
                VALUES ({Guid.NewGuid()},{id.ToString()},'valid');
            INSERT INTO "OpenIddictTokens" ("Id","Subject","Status") VALUES
                ({Guid.NewGuid()},{id.ToString()},'valid'), ({Guid.NewGuid()},'client:machine','valid');
            """, ct);
        await db.Database.MigrateAsync(ct);
        var user = await db.Users.SingleAsync(u => u.Id == id, ct);
        Assert.Equal("synthetic", user.PasswordHash);
        Assert.True(user.EmailConfirmed && user.TwoFactorEnabled && user.SuspendedAtUtc == null);
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT FROM "ConfirmationEmailJobs" j JOIN "ConfirmationEmailAttempts" a ON a."JobId" = j."Id"
                WHERE j."Id" = {job} AND j."Status" = 0 AND j."Purpose" = 0 AND a."Purpose" = 0)
              AND EXISTS (SELECT FROM "OpenIddictAuthorizations" WHERE "Subject" = {id.ToString()} AND "Status" = 'revoked')
              AND EXISTS (SELECT FROM "OpenIddictTokens" WHERE "Subject" = {id.ToString()} AND "Status" = 'revoked')
              AND EXISTS (SELECT FROM "OpenIddictTokens" WHERE "Subject" = 'client:machine' AND "Status" = 'valid') AS "Value"
            """).SingleAsync(ct));
    }
}
