using CacheOrchestrator.Configuration;
using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Entity;
using CacheOrchestrator.IntegrationTests.Infrastructure;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.Orchestration;
using CacheOrchestrator.OutputCache;
using CacheOrchestrator.Redis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CacheOrchestrator.IntegrationTests.Behavior;

/// <summary>A write that finishes while a read is running must not leave the old value in a cache.</summary>
[Collection("Redis")]
public sealed class LateFillTests(RedisFixture redis)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutputCache_DoesNotKeepAResponseStartedBeforeTheInvalidation()
    {
        var source = new Source();
        await using WebApplication app = await StartHttpAsync(source);
        using HttpClient client = app.GetTestClient();

        Task<string> first = client.GetStringAsync("/items/1", Token);
        await source.Started.WaitAsync(Token);
        source.Current = 2;
        await app.Services.GetRequiredService<ICacheOrchestratorInvalidator>().InvalidateEntityAsync("catalog", "items", 1, Token);
        // This request shares the running response. A rejected response makes it read the source itself.
        Task<string> waiter = client.GetStringAsync("/items/1", Token);
        await Task.Delay(100, Token);
        source.Release.SetResult();

        (await first).Should().Be("1");
        (await waiter).Should().Be("2");
        (await client.GetStringAsync("/items/1", Token)).Should().Be("2");
    }

    [Fact]
    public async Task OutputCache_KeepsAResponseWhenAnotherEntityIsInvalidated()
    {
        var source = new Source();
        await using WebApplication app = await StartHttpAsync(source);
        using HttpClient client = app.GetTestClient();

        Task<string> first = client.GetStringAsync("/items/1", Token);
        await source.Started.WaitAsync(Token);
        source.Current = 2;
        await app.Services.GetRequiredService<ICacheOrchestratorInvalidator>().InvalidateEntityAsync("catalog", "items", 7, Token);
        source.Release.SetResult();

        (await first).Should().Be("1");
        (await client.GetStringAsync("/items/1", Token)).Should().Be("1");
    }

    [Fact]
    public async Task OutputCache_RemovesAResponseInvalidatedWhileItIsBeingStored()
    {
        var source = new Source();
        source.Release.SetResult();
        var store = new InterceptedStore();
        await using WebApplication app = await StartHttpAsync(source, store);
        store.BeforeSet = async () =>
        {
            store.BeforeSet = null;
            source.Current = 2;
            await app.Services.GetRequiredService<ICacheOrchestratorInvalidator>().InvalidateEntityAsync("catalog", "items", 1, Token);
        };
        using HttpClient client = app.GetTestClient();

        (await client.GetStringAsync("/items/1", Token)).Should().Be("1");
        for (int attempt = 0; attempt < 100 && store.Count > 0; attempt++)
            await Task.Delay(20, Token);

        (await client.GetStringAsync("/items/1", Token)).Should().Be("2");
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task DataCache_DoesNotKeepAValueStartedBeforeTheInvalidation(bool hybrid, bool distributed, bool footprint)
    {
        string name = "late-" + Guid.NewGuid().ToString("N");
        await using ServiceProvider services = BuildData(hybrid, name, distributed);
        await using ServiceProvider other = BuildData(hybrid, name, distributed);
        var source = new Source();

        Task<string> first = ReadAsync(services, source, footprint);
        await source.Started.WaitAsync(Token);
        source.Current = 2;
        await InvalidateAsync(services, footprint);
        Task<string> waiter = ReadAsync(services, source, footprint);
        source.Release.SetResult();

        (await first).Should().Be("1");
        (await waiter).Should().Be("2");
        (await ReadAsync(services, source, footprint)).Should().Be("2");
        if (distributed)
            (await ReadAsync(other, source, footprint)).Should().Be("2");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task FusionCache_DoesNotKeepABackgroundRefreshStartedBeforeTheInvalidation(
        bool eager, bool footprint, bool invalidateElsewhere)
    {
        string name = "refresh-" + Guid.NewGuid().ToString("N");
        await using ServiceProvider services = BuildData(false, name, invalidateElsewhere, eager);
        await using ServiceProvider other = BuildData(false, name, invalidateElsewhere, eager);
        var source = new Source { Current = 0 };
        source.Release.SetResult();
        (await ReadAsync(services, source, footprint)).Should().Be("0");
        if (invalidateElsewhere)
            await ReadAsync(other, source, footprint);

        // Wait for the eager refresh or for expiration. The refresh then continues in the background.
        await Task.Delay(eager ? 1500 : 2300, Token);
        source.Current = 1;
        source.Hold();
        (await ReadAsync(services, source, footprint)).Should().Be("0", "the previous value is served during the refresh");
        await source.Started.WaitAsync(Token);
        source.Current = 2;
        await InvalidateAsync(invalidateElsewhere ? other : services, footprint);
        if (invalidateElsewhere)
            await Task.Delay(300, Token);
        source.Release.SetResult();
        await Task.Delay(300, Token);

        (await ReadAsync(services, source, footprint)).Should().Be("2");
    }

    [Fact]
    public async Task FusionCache_KeepsABackgroundRefreshWithoutInvalidation()
    {
        await using ServiceProvider services = BuildData(false, "refresh", distributed: false);
        var source = new Source { Current = 0 };
        source.Release.SetResult();
        await ReadAsync(services, source, footprint: true);
        await Task.Delay(2300, Token);
        source.Current = 1;
        source.Hold();
        (await ReadAsync(services, source, footprint: true)).Should().Be("0");
        source.Release.SetResult();
        await Task.Delay(300, Token);
        int reads = source.Reads;

        (await ReadAsync(services, source, footprint: true)).Should().Be("1");
        source.Reads.Should().Be(reads);
    }

    [Fact]
    public async Task FusionCache_RefreshFailureStillServesThePreviousValue()
    {
        await using ServiceProvider services = BuildData(false, "refresh", distributed: false);
        var source = new Source { Current = 0 };
        source.Release.SetResult();
        await ReadAsync(services, source, footprint: false);
        await Task.Delay(2300, Token);
        source.Fail = true;

        (await ReadAsync(services, source, footprint: false)).Should().Be("0");
    }

    private static async Task<string> ReadAsync(IServiceProvider services, Source source, bool footprint)
    {
        ICacheOrchestrator cache = services.GetRequiredService<ICacheOrchestrator>();
        CacheEntryRequest request = new() { Domain = "catalog", Key = "item" };
        if (!footprint)
            return (await cache.GetOrCreateAsync<string>(request, async token => await source.ReadAsync(token), Token))!;

        FootprintCacheBox<string?> box = await cache.GetOrCreateWithFootprintAsync<string>(
            request,
            async token => new FootprintCacheBox<string?>
            {
                Value = await source.ReadAsync(token),
                Footprint = new EntityFootprint(null).WithMembers([new EntityRef("items", "1")])
            },
            Token);
        return box.Value!;
    }

    private static async Task InvalidateAsync(IServiceProvider services, bool footprint)
    {
        ICacheOrchestratorInvalidator invalidator = services.GetRequiredService<ICacheOrchestratorInvalidator>();
        if (footprint)
            await invalidator.InvalidateEntityAsync("catalog", "items", 1, Token);
        else
            await invalidator.InvalidateDomainAsync("catalog", Token);
    }

    private ServiceProvider BuildData(bool hybrid, string cacheNamespace, bool distributed, bool eager = false)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Redis:Configuration"] = redis.ConnectionString,
            ["Cache:DataCacheInstances:default:Provider"] = distributed && !hybrid ? "Redis" : "InMemory",
            ["Cache:Namespace"] = cacheNamespace,
            ["Cache:Domains:catalog:Version"] = "1",
            ["Cache:Domains:catalog:DataCache:TtlSeconds"] = hybrid ? "60" : eager ? "10" : "2",
            ["Cache:Domains:catalog:FusionCache:JitterSeconds"] = "0",
            ["Cache:Domains:catalog:FusionCache:EagerRefreshRatio"] = eager ? "0.1" : "0",
        }).Build();
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddCacheOrchestratorAspNetCore(configuration);
        if (hybrid)
        {
            if (distributed)
                services.AddStackExchangeRedisCache(options => options.Configuration = redis.ConnectionString);
            services.AddHybridCache();
            services.AddCacheOrchestratorHybridCache();
        }
        else
        {
            if (distributed)
                services.AddRedisFusionCacheBackend(configuration);
            services.AddCacheOrchestratorFusionCache(configuration);
        }

        return services.BuildServiceProvider();
    }

    private static async Task<WebApplication> StartHttpAsync(Source source, IOutputCacheStore? store = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Domains:catalog:DataCache:Enabled"] = "false",
            ["Cache:Domains:catalog:OutputCache:TtlSeconds"] = "60",
        });
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
        if (store is not null)
            builder.Services.AddSingleton(store);
        WebApplication app = builder.Build();
        app.UseCacheOrchestrator();
        app.MapGet("/items/{id}", (int id, HttpContext http) => source.ReadAsync(http.RequestAborted))
            .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "items");
        await app.StartAsync(Token);
        return app;
    }

    /// <summary>Reads the current value first and returns it only after the release, like a slow query.</summary>
    private sealed class Source
    {
        private int _current = 1;
        private int _reads;
        private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Current { get => Volatile.Read(ref _current); set => Volatile.Write(ref _current, value); }
        public int Reads => Volatile.Read(ref _reads);
        public bool Fail { get; set; }
        public Task Started => _started.Task;
        public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Hold()
        {
            _started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public async Task<string> ReadAsync(CancellationToken cancellationToken)
        {
            string value = Current.ToString();
            Interlocked.Increment(ref _reads);
            _started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return Fail ? throw new InvalidOperationException("source down") : value;
        }
    }

    private sealed class InterceptedStore : IOutputCacheStore
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (byte[] Value, string[] Tags)> _entries = new();

        public Func<Task>? BeforeSet { get; set; }
        public int Count => _entries.Count;

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
        {
            foreach ((string key, (byte[] _, string[] tags)) in _entries)
            {
                if (tags.Contains(tag))
                    _entries.TryRemove(key, out _);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
            ValueTask.FromResult(_entries.TryGetValue(key, out (byte[] Value, string[] Tags) entry) ? entry.Value : null);

        public async ValueTask SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
        {
            if (BeforeSet is { } before)
                await before();
            _entries[key] = (value, tags ?? []);
        }
    }
}
