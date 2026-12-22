using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.Orchestration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CacheOrchestrator.FusionCache.UnitTests.Orchestration;

public sealed class FusionMemoryIsolationTests
{
    private static ServiceProvider Build(
        Dictionary<string, string?>? extra = null,
        Action<IServiceCollection>? configure = null)
    {
        Dictionary<string, string?> settings = new()
        {
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:Domains:catalog:DataCache:TtlSeconds"] = "300",
        };
        foreach ((string key, string? value) in extra ?? [])
            settings[key] = value;
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        ServiceCollection services = new();
        services.AddLogging();
        configure?.Invoke(services);
        services.AddCacheOrchestratorCore(configuration);
        services.AddCacheOrchestratorFusionCache(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ApplicationMemoryCache_LimitAndClear_DoNotAffectTheDataCache()
    {
        await using ServiceProvider provider = Build(configure: s => s.AddMemoryCache(o => o.SizeLimit = 1));
        ICacheOrchestrator cache = provider.GetRequiredService<ICacheOrchestrator>();
        int runs = 0;
        ValueTask<string?> ReadAsync() => cache.GetOrCreateAsync(
            new CacheEntryRequest { Domain = "catalog", Key = "product:1" },
            _ => ValueTask.FromResult<string?>("value-" + ++runs),
            TestContext.Current.CancellationToken);

        (await ReadAsync()).Should().Be("value-1");
        var application = (MemoryCache)provider.GetRequiredService<IMemoryCache>();
        application.Count.Should().Be(0);
        application.Clear();
        (await ReadAsync()).Should().Be("value-1");
    }

    [Fact]
    public async Task MaxMemoryEntries_BoundsEntries_AndKeepsInvalidationWorking()
    {
        const int limit = 20;
        await using ServiceProvider provider = Build(new()
        {
            ["Cache:DataCacheInstances:default:MaxMemoryEntries"] = limit.ToString(),
        });
        ICacheOrchestrator cache = provider.GetRequiredService<ICacheOrchestrator>();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        int runs = 0;
        ValueTask<string?> ReadAsync(int id) => cache.GetOrCreateAsync(
            new CacheEntryRequest { Domain = "catalog", Key = "product:" + id },
            _ => ValueTask.FromResult<string?>("value-" + ++runs),
            cancellationToken);

        for (int id = 0; id < limit; id++)
            await ReadAsync(id);
        runs.Should().Be(limit);
        for (int id = 0; id < limit; id++)
            await ReadAsync(id);
        runs.Should().Be(limit, "entries within the limit stay cached");

        // The cache is full here, so the invalidation marker must not need free capacity.
        (await provider.GetRequiredService<ICacheOrchestratorInvalidator>()
            .InvalidateDomainAsync("catalog", cancellationToken)).DataCacheSucceeded.Should().BeTrue();
        await ReadAsync(0);
        runs.Should().Be(limit + 1);

        for (int id = 100; id < 100 + (limit * 5); id++)
            await ReadAsync(id);
        int before = runs;
        for (int id = 100; id < 100 + (limit * 5); id++)
            await ReadAsync(id);
        (runs - before).Should().BeGreaterThanOrEqualTo(limit * 4, "only the configured number fits");
    }
}
