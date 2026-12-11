using System.Security.Cryptography;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Persistence;
using Testcontainers.PostgreSql;

namespace WebApi.IntegrationTests.PostgreSql;

public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private PostgreSqlApiFactory? _factory;
    private string? _connectionString;

    public IServiceProvider Services => _factory!.Services;
    internal CaptureActivities Traces => _factory!.Traces;
    public HttpClient CreateClient() => _factory!.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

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

            _factory = new PostgreSqlApiFactory(_connectionString);
            using var scope = Services.CreateScope();
            var environment = scope.ServiceProvider.GetRequiredService<IHostEnvironment>();
            var configured = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetConnectionString();
            if (!environment.IsProduction() || configured != _connectionString)
                throw new InvalidOperationException("The test host must use Production and the owned test database.");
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
            .UseNpgsql(_connectionString).Options);
    }

    public async Task ResetAsync()
    {
        await using var context = CreateContext();
        // Both tables are listed explicitly; migration history is retained.
        await context.Database.ExecuteSqlRawAsync("TRUNCATE TABLE \"Person\", \"Country\"",
            TestContext.Current.CancellationToken);
    }

    public Task PauseDatabaseAsync(CancellationToken token) => _container!.PauseAsync(token);
    public Task UnpauseDatabaseAsync(CancellationToken token) => _container!.UnpauseAsync(token);

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_factory is not null) await _factory.DisposeAsync();
        }
        finally
        {
            if (_container is not null) await _container.DisposeAsync();
        }
    }
}
