#if NET10_0_OR_GREATER
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Identity;
using CacheOrchestrator.Invalidation;
using NSubstitute;
using CacheOrchestrator.Sample.Data;
using CacheOrchestrator.Sample.Endpoints;
using CacheOrchestrator.Sample.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Text.Json;

namespace CacheOrchestrator.IntegrationTests.Behavior;

public sealed class PlaygroundConsistencyTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"playground-{Guid.NewGuid():N}.db");
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:Domains:catalog:Version"] = "1",
            ["Cache:Domains:product-crud:Version"] = "1",
            ["Cache:Domains:product-search:Version"] = "1",
            ["Cache:DomainDefaults:DataCache:TtlSeconds"] = "60",
            ["Cache:DomainDefaults:OutputCache:TtlSeconds"] = "60"
        });
        builder.Services.Configure<SampleSqliteOptions>(o => o.SqlitePath = _file);
        builder.Services.AddSingleton<PlaygroundProductStore>();
        builder.Services.AddCacheOrchestrator(builder.Configuration);
        builder.Services.AddCacheIdentityContract<ProductSearchIdentityContract>();
        _app = builder.Build();
        var store = _app.Services.GetRequiredService<PlaygroundProductStore>();
        await store.EnsureCreatedAndSeedAsync(Token);
        await store.UpsertAsync("Abc", "case", 21, DateTimeOffset.UtcNow, Token);
        _app.UseRouting();
        _app.UseProductIdentity();
        _app.UseCacheOrchestrator();
        _app.MapGettingStartedEndpoints();
        _app.MapDemoStudioEndpoints();
        _app.MapPostIdentityDemoEndpoints();
        await _app.StartAsync(Token);
        _client = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _file, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared
        }.ConnectionString);
        SqliteConnection.ClearPool(connection);
        File.Delete(_file);
    }

    private async Task Save(string path, decimal price)
    {
        using var response = await _client.PutAsJsonAsync(path, new { name = "test", price }, Token);
        response.EnsureSuccessStatusCode();
    }

    private async Task<decimal> Price(string path) =>
        (await _client.GetFromJsonAsync<JsonElement>(path, Token)).GetProperty("price").GetDecimal();

    [Fact]
    public async Task WritesRefreshBothProductProjections()
    {
        const string catalog = "/api/products/42";
        const string crud = "/api/crud/products/42";
        foreach (var (path, price) in new[] { (catalog, 10), (catalog, 99), (crud, 101) })
        {
            await Save(path, price);
            Assert.Equal(price, await Price(catalog));
            Assert.Equal(price, await Price(crud));
        }
    }

    [Fact]
    public async Task ExistingSqliteRow_UsesOneIdentityAcrossCaseAliases()
    {
        const string crud = "/api/crud/products/";
        Assert.Equal(21, await Price(crud + "Abc"));
        await Save(crud + "abc", 22);
        Assert.Equal(22, await Price(crud + "Abc"));
        Assert.Equal(22, await Price(crud + "abc"));
        var store = _app.Services.GetRequiredService<PlaygroundProductStore>();
        await store.UpsertAsync("Abc", "case", 23, DateTimeOffset.UtcNow, Token);
        using var purge = await _client.PostAsync("/api/demo/invalidate-entity/product-crud/products/Abc", null, Token);
        purge.EnsureSuccessStatusCode();
        Assert.Equal(23, await Price(crud + "abc"));
        Assert.NotEqual(ProductCache.CanonicalId("\u00c4"), ProductCache.CanonicalId("\u00e4"));
    }

    [Theory]
    [InlineData("abc", " abc")]
    [InlineData("abc ", "abc")]
    [InlineData(" abc", "sqlite:20616263")]
    [InlineData("f1224567e89b12d3a456426614174000", "f1224567-e89b-12d3-a456-426614174000")]
    [InlineData("042", "42")]
    [InlineData("\u00c4", "\u00e4")]
    public async Task DistinctSqliteRows_RemainIndependentAcrossFillsAndPurges(string first, string second)
    {
        const string crud = "/api/crud/products/";
        string a = crud + Uri.EscapeDataString(first);
        string b = crud + Uri.EscapeDataString(second);
        await Save(a, 20);
        await Save(b, 30);
        Assert.Equal(20, await Price(a));
        Assert.Equal(30, await Price(b));
        await Save(a, 40);
        Assert.Equal(40, await Price(a));
        Assert.Equal(30, await Price(b));
        var store = _app.Services.GetRequiredService<PlaygroundProductStore>();
        await store.UpsertAsync(second, "changed", 50, DateTimeOffset.UtcNow, Token);
        using var purge = await _client.PostAsync(
            "/api/demo/invalidate-entity/product-crud/products/" + Uri.EscapeDataString(second), null, Token);
        purge.EnsureSuccessStatusCode();
        Assert.Equal(50, await Price(b));
        Assert.Equal(40, await Price(a));
    }

    [Fact]
    public async Task RemovalEvictsBothProjections()
    {
        const string catalog = "/api/products/42";
        const string crud = "/api/crud/products/42";
        await Save(catalog, 10);
        Assert.Equal(10, await Price(catalog));
        Assert.Equal(10, await Price(crud));
        await using var db = new SqliteConnection($"Data Source={_file};Pooling=False");
        await db.OpenAsync(Token);
        await using var delete = db.CreateCommand();
        delete.CommandText = "DELETE FROM Products WHERE Id = '42'";
        Assert.Equal(1, await delete.ExecuteNonQueryAsync(Token));
        Assert.True(await ProductCache.InvalidateAsync(
            _app.Services.GetRequiredService<ICacheOrchestratorInvalidator>(), "42", _app.Logger));
        foreach (string path in new[] { catalog, crud })
        {
            using var response = await _client.GetAsync(path, Token);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task PartialPurge_StillAttemptsOtherProjection()
    {
        var inv = Substitute.For<ICacheOrchestratorInvalidator>();
        inv.InvalidateEntityAsync(Arg.Any<string>(), "products", "42", Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(new CacheInvalidationResult(
                "42", [], call.ArgAt<string>(0) == "catalog", true)));
        Assert.False(await ProductCache.InvalidateAsync(inv, "42", _app.Logger));
        await inv.Received(1).InvalidateEntityAsync("catalog", "products", "42", Arg.Any<CancellationToken>());
        await inv.Received(1).InvalidateEntityAsync("product-crud", "products", "42", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchResponse_UsesNormalizedDefaults()
    {
        using var response = await _client.PostAsJsonAsync("/api/demo/search", new { q = " Pear ", sort = "  ", page = 0 }, Token);
        var data = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal("pear", data.GetProperty("q").GetString());
        Assert.Equal("relevance", data.GetProperty("sort").GetString());
        Assert.Equal(1, data.GetProperty("page").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchResponse_ContainsOnlyNormalizedSearchInput(bool reverse)
    {
        object[] requests =
        [
            new { Q = " Banana ", Page = 2, Sort = " PRICE ", uiHint = "first" },
            new { q = "banana", page = 2, sort = "price", uiHint = "second" }
        ];
        if (reverse)
            Array.Reverse(requests);
        string? previous = null;
        foreach (object body in requests)
        {
            using var response = await _client.PostAsJsonAsync("/api/demo/search", body,
                new JsonSerializerOptions(), Token);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
            Assert.Equal("banana", data.GetProperty("q").GetString());
            Assert.Equal("price", data.GetProperty("sort").GetString());
            Assert.Equal(2, data.GetProperty("page").GetInt32());
            Assert.False(data.TryGetProperty("uiHint", out _));
            previous ??= data.GetRawText();
            Assert.Equal(previous, data.GetRawText());
        }
    }
}
#endif
