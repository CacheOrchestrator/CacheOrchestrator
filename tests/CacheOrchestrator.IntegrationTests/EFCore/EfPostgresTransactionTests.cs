using CacheOrchestrator.EFCore;
using CacheOrchestrator.IntegrationTests.Infrastructure;
using CacheOrchestrator.Invalidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using System.Data.Common;

namespace CacheOrchestrator.IntegrationTests.EFCore;

/// <summary>
/// Npgsql returns the same <see cref="DbTransaction"/> instance for every transaction on a physical connection.
/// Each transaction must still own its pending invalidations.
/// </summary>
[Collection("Postgres")]
public sealed class EfPostgresTransactionTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const int Rounds = 12;
    private readonly List<string> _invalidated = [];
    private readonly HashSet<object> _transactions = new(ReferenceEqualityComparer.Instance);
    private ServiceProvider _services = null!;

    public async ValueTask InitializeAsync()
    {
        ICacheOrchestratorInvalidator invalidator = Substitute.For<ICacheOrchestratorInvalidator>();
        invalidator.InvalidateEntitiesAsync(default!, default!, default!, default).ReturnsForAnyArgs(call =>
        {
            _invalidated.AddRange(call.ArgAt<IEnumerable<string>>(2));
            return new CacheInvalidationResult("rows", [], true, true, []);
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(invalidator);
        services.AddCacheOrchestratorEfCoreInvalidation(new ConfigurationBuilder().Build());
        _services = services.BuildServiceProvider();
        await using PostgresDb db = CreateContext();
        await db.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task OwnedTransaction_InvalidatesOnlyAfterItsOwnCommit()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        for (int round = 0; round < Rounds; round++)
        {
            await using PostgresDb db = CreateContext();
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            _transactions.Add(transaction.GetDbTransaction());
            Row row = await AddRowAsync(db);
            await CompleteAsync(transaction, round, row);
        }

        _transactions.Should().HaveCountLessThan(Rounds, "the test relies on Npgsql reusing the transaction instance");
    }

    [Fact]
    public void SynchronousTransaction_InvalidatesOnlyAfterItsOwnCommit()
    {
        for (int round = 0; round < Rounds; round++)
        {
            using PostgresDb db = CreateContext();
            using IDbContextTransaction transaction = db.Database.BeginTransaction();
            var row = new Row { Name = "row" };
            db.Rows.Add(row);
            db.SaveChanges();
            _invalidated.Should().BeEmpty("the transaction is still open");
            transaction.Commit();
            AssertInvalidated(row);
        }
    }

    [Fact]
    public async Task PlainSaveChanges_BetweenTransactions_NeverLosesInvalidation()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        for (int round = 0; round < Rounds; round++)
        {
            await using (PostgresDb plain = CreateContext())
            {
                var saved = new Row { Name = "plain" };
                plain.Rows.Add(saved);
                await plain.SaveChangesAsync(cancellationToken);
                AssertInvalidated(saved);
            }

            await using PostgresDb db = CreateContext();
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            Row row = await AddRowAsync(db);
            await CompleteAsync(transaction, round, row);
        }
    }

    [Fact]
    public async Task SharedExternalTransaction_KeepsWorkOfEveryContext()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        for (int round = 0; round < Rounds; round++)
        {
            await using PostgresDb owner = CreateContext();
            DbConnection connection = owner.Database.GetDbConnection();
            await connection.OpenAsync(cancellationToken);
            await using DbTransaction external = await connection.BeginTransactionAsync(cancellationToken);

            await using PostgresDb first = CreateContext(connection);
            await first.Database.UseTransactionAsync(external, cancellationToken);
            Row firstRow = await AddRowAsync(first);

            await using PostgresDb second = CreateContext(connection);
            await using IDbContextTransaction transaction =
                (await second.Database.UseTransactionAsync(external, cancellationToken))!;
            Row secondRow = await AddRowAsync(second);
            await CompleteAsync(transaction, round, firstRow, secondRow);
        }
    }

    private async Task<Row> AddRowAsync(PostgresDb db)
    {
        var row = new Row { Name = "row" };
        db.Rows.Add(row);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _invalidated.Should().BeEmpty("the transaction is still open");
        return row;
    }

    private async Task CompleteAsync(IDbContextTransaction transaction, int round, params Row[] rows)
    {
        if (round % 3 == 1)
        {
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
            _invalidated.Should().BeEmpty("a rollback discards pending invalidation");
            return;
        }

        await transaction.CommitAsync(TestContext.Current.CancellationToken);
        AssertInvalidated(rows);
    }

    private void AssertInvalidated(params Row[] rows)
    {
        _invalidated.Should().BeEquivalentTo(rows.Select(row => row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        _invalidated.Clear();
    }

    private PostgresDb CreateContext(DbConnection? connection = null)
    {
        // One physical connection makes the instance reuse deterministic.
        string connectionString = postgres.ConnectionString + ";Database=co_tx;Maximum Pool Size=1";
        var builder = new DbContextOptionsBuilder<PostgresDb>();
        _ = connection is null ? builder.UseNpgsql(connectionString) : builder.UseNpgsql(connection);
        builder.AddCacheOrchestratorInvalidation(_services);
        return new PostgresDb(builder.Options);
    }

    public sealed class PostgresDb(DbContextOptions<PostgresDb> options) : DbContext(options)
    {
        public DbSet<Row> Rows => Set<Row>();
    }

    [CacheEntity("tx", "rows")]
    public sealed class Row
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }
}
