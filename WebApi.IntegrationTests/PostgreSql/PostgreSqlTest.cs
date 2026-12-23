namespace WebApi.IntegrationTests.PostgreSql;

// xUnit creates a new test instance for each case. Only the container and schema are shared.
public abstract class PostgreSqlTest(PostgreSqlFixture database) : IAsyncLifetime
{
    protected PostgreSqlFixture Database => database;
    private protected PostgreSqlApiFactory Api { get; } = database.CreateApi();

    public virtual async ValueTask InitializeAsync()
    {
        await Database.ResetAsync(TestContext.Current.CancellationToken);
        Database.VerifyHost(Api.Services);
    }

    public ValueTask DisposeAsync() => Api.DisposeAsync();
}
