using Testcontainers.PostgreSql;

namespace CacheOrchestrator.IntegrationTests.Infrastructure;

/// <summary>
/// Shared PostgreSQL container for integration tests marked with <c>[Collection("Postgres")]</c>.
/// Requires a working Docker engine (local Desktop or GitHub Actions runner).
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    /// <summary>Pinned image used by all PostgreSQL Testcontainers in this project.</summary>
    public const string PostgresImage = "postgres:17-alpine";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder(PostgresImage)
        .WithCleanUp(true)
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        try
        {
            await _container.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Failed to start PostgreSQL Testcontainer. Docker must be available and running.", ex);
        }
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync().ConfigureAwait(false);
}

[CollectionDefinition("Postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
}
