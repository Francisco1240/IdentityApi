using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Persistence;

namespace WebApi.IntegrationTests.PostgreSql;

[Collection("PostgreSql"), Trait("Category", "PostgreSql")]
public sealed class DatabaseHealthChecksTests(PostgreSqlFixture fixture) : PostgreSqlTest(fixture)
{
    [Fact]
    public async Task Readiness_RecoversAfterTemporaryDatabaseUnavailabilityWithoutRestartingHost()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        var token = budget.Token;
        using var client = Api.CreateClient();
        var services = Api.Services;
        using var initialScope = services.CreateScope();
        var connectionString = initialScope.ServiceProvider.GetRequiredService<ApplicationDbContext>()
            .Database.GetConnectionString();
        using var initial = await client.GetAsync("/health/ready", token);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        Assert.Equal("Healthy", await initial.Content.ReadAsStringAsync(token));
        try
        {
            await Database.PauseDatabaseAsync(token);
            using var live = await client.GetAsync("/health/live", token);
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            Assert.Equal("Healthy", await live.Content.ReadAsStringAsync(token));
            using var ready = await client.GetAsync("/health/ready", token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            Assert.Equal("Unhealthy", await ready.Content.ReadAsStringAsync(token));
            Assert.Same(services, Api.Services);
            using var pausedScope = Api.Services.CreateScope();
            Assert.True(connectionString == pausedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Database.GetConnectionString(), "The connection must remain unchanged while PostgreSQL is paused.");
        }
        finally
        {
            // Recovery has its own budget even when the assertion/test was cancelled.
            using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await Database.UnpauseDatabaseAsync(recovery.Token);
        }

        // Poll an observable condition within a deadline instead of assuming a fixed startup delay.
        while (true)
        {
            using var ready = await client.GetAsync("/health/ready", token);
            if (ready.IsSuccessStatusCode)
            {
                Assert.Equal("Healthy", await ready.Content.ReadAsStringAsync(token));
                break;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), token);
        }
        Assert.Same(services, Api.Services);
        using var recoveredScope = Api.Services.CreateScope();
        Assert.True(connectionString == recoveredScope.ServiceProvider.GetRequiredService<ApplicationDbContext>()
            .Database.GetConnectionString(), "The connection must remain unchanged after PostgreSQL resumes.");
    }
}
