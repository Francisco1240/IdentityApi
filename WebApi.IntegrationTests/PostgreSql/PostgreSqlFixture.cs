using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Persistence;
using Testcontainers.PostgreSql;

namespace WebApi.IntegrationTests.PostgreSql;

public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private string? _connectionString;

    public async ValueTask InitializeAsync()
    {
        // No Docker work during discovery. Nothing accepts an external database connection.
        _container = new PostgreSqlBuilder("postgres:18.7")
            .WithDatabase($"identityapi_tests_{Guid.NewGuid():N}")
            .WithUsername("identityapi_tests")
            .WithPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(24)))
            .Build();
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await _container.StartAsync(startup.Token);
            _connectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
            {
                GssEncryptionMode = GssEncryptionMode.Disable
            }.ConnectionString;

            // Migrations and cleanup use only this container-derived connection, never host configuration.
            await using (var context = CreateContext())
                await context.Database.MigrateAsync(startup.Token);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private ApplicationDbContext CreateContext()
    {
        if (_container is null || _connectionString is null)
            throw new InvalidOperationException("The owned test container has not been initialized.");
        return new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(_connectionString).Options, NullLogger<ApplicationDbContext>.Instance);
    }

    internal async ValueTask ResetAsync(CancellationToken token)
    {
        // The collection runs serially in a disposable database. Attempts have no FK,
        // so deleting users alone would leave quota history from earlier cases.
        await using var db = CreateContext();
        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM "ConfirmationEmailAttempts";
            TRUNCATE TABLE "SecurityAuditEvents";
            DELETE FROM "OpenIddictTokens";
            DELETE FROM "OpenIddictAuthorizations";
            DELETE FROM "OpenIddictScopes";
            DELETE FROM "OpenIddictApplications";
            DELETE FROM "AspNetUsers";
            DELETE FROM "AspNetRoles";
            """, token);
    }

    internal PostgreSqlApiFactory CreateApi()
    {
        var api = new PostgreSqlApiFactory(_connectionString ?? throw new InvalidOperationException());
        api.ClientOptions.BaseAddress = new Uri("https://localhost");
        api.ClientOptions.AllowAutoRedirect = false;
        return api;
    }

    internal void VerifyHost(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var environment = scope.ServiceProvider.GetRequiredService<IHostEnvironment>();
        var configured = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetConnectionString();
        if (!environment.IsEnvironment("Testing") || configured != _connectionString)
            throw new InvalidOperationException("The test host must use Testing and the owned test database.");
    }

    public Task PauseDatabaseAsync(CancellationToken token) => _container!.PauseAsync(token);
    public Task UnpauseDatabaseAsync(CancellationToken token) => _container!.UnpauseAsync(token);

    public async ValueTask DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
    }
}
