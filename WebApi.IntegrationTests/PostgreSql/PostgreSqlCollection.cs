namespace WebApi.IntegrationTests.PostgreSql;

// Only database tests share this collection; the existing tests remain independent.
[CollectionDefinition("PostgreSql")]
public sealed class PostgreSqlCollection : ICollectionFixture<PostgreSqlFixture>;
