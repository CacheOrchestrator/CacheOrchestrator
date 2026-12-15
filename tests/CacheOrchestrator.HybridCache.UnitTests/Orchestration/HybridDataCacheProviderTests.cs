using CacheOrchestrator.Configuration;
using CacheOrchestrator.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MsHybrid = Microsoft.Extensions.Caching.Hybrid;

namespace CacheOrchestrator.HybridCache.UnitTests.Orchestration;

public class HybridDataCacheProviderTests
{
    private readonly MsHybrid.HybridCache _cache = Substitute.For<MsHybrid.HybridCache>();
    private readonly CacheOrchestrator.HybridCache.HybridDataCacheProvider _sut;

    public HybridDataCacheProviderTests()
    {
        _sut = new CacheOrchestrator.HybridCache.HybridDataCacheProvider(
            _cache,
            CreateOptions(),
            NullLogger<CacheOrchestrator.HybridCache.HybridDataCacheProvider>.Instance);
    }

    [Fact]
    public void Name_IsHybridCache() => _sut.Name.Should().Be("HybridCache");

    [Fact]
    public void Capabilities_DescribeHybridProviderSurface()
    {
        DataCacheProviderCapabilities capabilities = _sut.Capabilities;

        capabilities.SupportsNamedInstances.Should().BeFalse();
        capabilities.SupportsFailSafe.Should().BeFalse();
        capabilities.SupportsEagerRefresh.Should().BeFalse();
        capabilities.SupportsBackplane.Should().BeFalse();
        capabilities.SupportsBatchInvalidation.Should().BeTrue();
    }

    [Fact]
    public async Task GetOrCreateAsync_CallsHybridWithKeyTagsAndDataCacheTtl()
    {
        string? passedKey = null;
        MsHybrid.HybridCacheEntryOptions? passedOptions = null;
        IEnumerable<string>? passedTags = null;

        _cache
            .GetOrCreateAsync(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<string>>>(),
                Arg.Any<Func<Func<CancellationToken, ValueTask<string>>, CancellationToken, ValueTask<HybridProviderCacheEntry<string>>>>(),
                Arg.Any<MsHybrid.HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                passedKey = callInfo.ArgAt<string>(0);
                passedOptions = callInfo.ArgAt<MsHybrid.HybridCacheEntryOptions?>(3);
                passedTags = callInfo.ArgAt<IEnumerable<string>?>(4);
                return ValueTask.FromResult(new HybridProviderCacheEntry<string>
                {
                    Value = "hit",
                    MaterializationId = Guid.NewGuid()
                });
            });

        DomainCacheOptions domain = new()
        {
            Domain = "products",
            VersionHex = "v",
            DataCacheTtl = TimeSpan.FromMinutes(5),
            DataCacheInstanceName = "default",
            DataCacheNamespace = "shop-dc",
        };

        DataCacheProviderRequest request = new()
        {
            Key = "products:v:product:1",
            InstanceName = "default",
            Tags = ["domain:products", "entity:products:product:1"],
            DomainOptions = domain,
        };

        DataCacheProviderResult<string> result = await _sut.GetOrCreateAsync(
            request,
            _ => ValueTask.FromResult("fresh"),
            TestContext.Current.CancellationToken);

        result.Value.Should().Be("hit");
        result.Outcome.Should().Be(DataCacheProviderOutcome.Cached);
        passedKey.Should().Be("shop-dc:products:v:product:1");
        passedOptions!.Expiration.Should().Be(TimeSpan.FromMinutes(5));
        passedOptions.LocalCacheExpiration.Should().Be(TimeSpan.FromMinutes(5));
        passedTags.Should().Equal("shop-dc:domain:products", "shop-dc:entity:products:product:1");
    }

    [Fact]
    public async Task GetOrCreateAsync_ReusesPreparedOptionsForSnapshot_AndRebuildsForNewSnapshot()
    {
        List<string> keys = [];
        List<MsHybrid.HybridCacheEntryOptions?> entryOptions = [];
        _cache
            .GetOrCreateAsync(
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask<string>>>(),
                Arg.Any<Func<Func<CancellationToken, ValueTask<string>>, CancellationToken, ValueTask<HybridProviderCacheEntry<string>>>>(),
                Arg.Any<MsHybrid.HybridCacheEntryOptions?>(),
                Arg.Any<IEnumerable<string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                keys.Add(callInfo.ArgAt<string>(0));
                entryOptions.Add(callInfo.ArgAt<MsHybrid.HybridCacheEntryOptions?>(3));
                return ValueTask.FromResult(new HybridProviderCacheEntry<string>
                {
                    Value = "hit",
                    MaterializationId = Guid.NewGuid()
                });
            });

        DomainCacheOptions firstSnapshot = new()
        {
            Domain = "products",
            DataCacheNamespace = "shop one",
            DataCacheTtl = TimeSpan.FromMinutes(5)
        };
        DataCacheProviderRequest firstRequest = new()
        {
            Key = "products:v1:1",
            InstanceName = "default",
            Tags = ["domain:products"],
            DomainOptions = firstSnapshot
        };
        DomainCacheOptions reloadedSnapshot = new()
        {
            Domain = "products",
            DataCacheNamespace = "shop two",
            DataCacheTtl = TimeSpan.FromMinutes(10)
        };
        DataCacheProviderRequest reloadedRequest = new()
        {
            Key = firstRequest.Key,
            InstanceName = firstRequest.InstanceName,
            Tags = firstRequest.Tags,
            DomainOptions = reloadedSnapshot
        };

        await _sut.GetOrCreateAsync(firstRequest, Factory, TestContext.Current.CancellationToken);
        await _sut.GetOrCreateAsync(firstRequest, Factory, TestContext.Current.CancellationToken);
        await _sut.GetOrCreateAsync(reloadedRequest, Factory, TestContext.Current.CancellationToken);

        entryOptions[0].Should().BeSameAs(entryOptions[1]);
        entryOptions[2].Should().NotBeSameAs(entryOptions[0]);
        entryOptions[2]!.Expiration.Should().Be(TimeSpan.FromMinutes(10));
        keys.Should().Equal(
            "shop%20one:products:v1:1",
            "shop%20one:products:v1:1",
            "shop%20two:products:v1:1");
    }

    [Fact]
    public async Task InvalidateAsync_DelegatesTagsToHybrid()
    {
        await _sut.InvalidateAsync(
            new DataCacheInvalidationRequest { Tags = ["domain:products"] },
            TestContext.Current.CancellationToken);

        await _cache.Received(1).RemoveByTagAsync("shop-dc:domain:products", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateAsync_WithInstanceName_StillUsesSingleHybridCache()
    {
        await _sut.InvalidateAsync(
            new DataCacheInvalidationRequest
            {
                InstanceName = "secondary",
                Tags = ["domain:products"]
            },
            TestContext.Current.CancellationToken);

        await _cache.Received(1).RemoveByTagAsync("shop-dc-secondary:domain:products", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateInvalidMarkerCannotEvictARefreshedEntry(bool taggedReader)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHybridCache();
        await using var sp = services.BuildServiceProvider();
        var cache = new PausingCache(sp.GetRequiredService<MsHybrid.HybridCache>());
        var provider = CreateProvider(cache);
        var request = Request("item");
        var token = TestContext.Current.CancellationToken;
        int calls = 0;
        ValueTask<int> Load(CancellationToken _) => ValueTask.FromResult(Interlocked.Increment(ref calls));
        ValueTask<DataCacheProviderResult<int>> Tagged() =>
            provider.GetOrCreateWithTagsAsync(request, Load, _ => ["child"], token);

        (await Tagged()).Value.Should().Be(1);
        await cache.ExpireMarkerAsync(token);
        cache.PauseMarkerRead = true;
        var late = (taggedReader ? Tagged() : provider.GetOrCreateAsync(request, Load, token)).AsTask();
        await cache.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        try
        {
            (await Tagged().AsTask().WaitAsync(TimeSpan.FromSeconds(5), token)).Value.Should().Be(2);
            (await Tagged()).Outcome.Should().Be(DataCacheProviderOutcome.Cached);
        }
        finally
        {
            cache.Resume.TrySetResult();
        }

        var result = await late.WaitAsync(TimeSpan.FromSeconds(5), token);
        result.Value.Should().Be(2);
        result.Outcome.Should().Be(DataCacheProviderOutcome.Cached);
        calls.Should().Be(2);
        cache.Removals.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stale_local_footprint_cannot_remove_a_newer_distributed_value(bool tagged)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<Microsoft.Extensions.Caching.Distributed.IDistributedCache>(new SharedCache());
        services.AddHybridCache();
        await using var first = services.BuildServiceProvider();
        await using var second = services.BuildServiceProvider();
        var cache = new PausingCache(first.GetRequiredService<MsHybrid.HybridCache>());
        var local = CreateProvider(cache);
        var peer = CreateProvider(second.GetRequiredService<MsHybrid.HybridCache>());
        var request = Request("item");
        var token = TestContext.Current.CancellationToken;
        static ValueTask<int> Load(CancellationToken _) => ValueTask.FromResult(1);
        await local.GetOrCreateWithTagsAsync(request, Load, _ => ["child"], token);
        await cache.ExpireMarkerAsync(token);
        await peer.SetAsync(request, 2, token);

        var result = tagged
            ? await local.GetOrCreateWithTagsAsync(request, Load, _ => ["child"], token)
            : await local.GetOrCreateAsync(request, Load, token);
        result.Value.Should().Be(2);
        result.Outcome.Should().Be(DataCacheProviderOutcome.Cached);
        cache.Removals.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shared_L2_footprint_refreshes_on_a_cold_peer_or_after_local_delivery(bool warm)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<Microsoft.Extensions.Caching.Distributed.IDistributedCache>(new SharedCache());
        services.AddHybridCache();
        await using var first = services.BuildServiceProvider();
        await using var second = services.BuildServiceProvider();
        var writer = CreateProvider(first.GetRequiredService<MsHybrid.HybridCache>());
        var reader = CreateProvider(second.GetRequiredService<MsHybrid.HybridCache>());
        var request = Request("item");
        var token = TestContext.Current.CancellationToken;
        int loads = 0;
        ValueTask<DataCacheProviderResult<int>> Read(HybridDataCacheProvider provider) =>
            provider.GetOrCreateWithTagsAsync(request, _ => ValueTask.FromResult(++loads),
                _ => ["domain:products", "child"], token);

        (await Read(writer)).Value.Should().Be(1);
        if (warm)
            (await Read(reader)).Outcome.Should().Be(DataCacheProviderOutcome.Cached);

        // Only the marker carries this tag. A shared L2 does not deliver invalidations to a warm L1.
        var invalidation = new DataCacheInvalidationRequest { Tags = ["child"] };
        await writer.InvalidateAsync(invalidation, token);
        if (warm)
            await reader.InvalidateAsync(invalidation, token);

        var refreshed = await Read(reader);
        refreshed.Value.Should().Be(2);
        refreshed.Outcome.Should().Be(DataCacheProviderOutcome.Materialized);
        (await Read(reader)).Outcome.Should().Be(DataCacheProviderOutcome.Cached);
        loads.Should().Be(2);
    }

    [Fact]
    public async Task ConcurrentEviction_CancelledWaiterLeavesOtherKeysAndOwnerUnaffected()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHybridCache();
        await using var sp = services.BuildServiceProvider();
        var cache = new PausingCache(sp.GetRequiredService<MsHybrid.HybridCache>());
        var provider = CreateProvider(cache);
        var token = TestContext.Current.CancellationToken;
        ValueTask<DataCacheProviderResult<string>> Read(string key, CancellationToken cancellationToken) =>
            provider.GetOrCreateWithTagsAsync(Request(key), Factory, _ => ["child"], cancellationToken);

        await Read("other", token);
        await cache.ExpireMarkerAsync(token);
        await Read("item", token);
        await cache.ExpireMarkerAsync(token);
        cache.PauseRemoval = true;
        var owner = Read("item", token).AsTask();
        await cache.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        try
        {
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var waiter = Read("item", caller.Token).AsTask();
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5), token));
            var other = await Read("other", token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), token);
            other.Outcome.Should().Be(DataCacheProviderOutcome.Materialized);
        }
        finally
        {
            cache.Resume.TrySetResult();
        }

        (await owner.WaitAsync(TimeSpan.FromSeconds(5), token)).Outcome.Should().Be(DataCacheProviderOutcome.Materialized);
        (await Read("item", token)).Outcome.Should().Be(DataCacheProviderOutcome.Cached);
        cache.Removals.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentEviction_WaiterCanRecoverAfterOwnerCompletesOrCancels(bool cancelOwner)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHybridCache();
        await using var sp = services.BuildServiceProvider();
        var cache = new PausingCache(sp.GetRequiredService<MsHybrid.HybridCache>());
        var provider = CreateProvider(cache);
        var token = TestContext.Current.CancellationToken;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
        int calls = 0;
        ValueTask<int> Load(CancellationToken _) => ValueTask.FromResult(Interlocked.Increment(ref calls));
        ValueTask<DataCacheProviderResult<int>> Read(CancellationToken cancellationToken) =>
            provider.GetOrCreateWithTagsAsync(Request("item"), Load, _ => ["child"], cancellationToken);

        await Read(token);
        await cache.ExpireMarkerAsync(token);
        cache.PauseRemoval = true;
        var owner = Read(caller.Token).AsTask();
        await cache.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        var waiter = Read(token).AsTask();
        if (cancelOwner)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner.WaitAsync(TimeSpan.FromSeconds(5), token));
        }
        else
        {
            cache.Resume.TrySetResult();
            (await owner.WaitAsync(TimeSpan.FromSeconds(5), token)).Value.Should().Be(2);
        }

        (await waiter.WaitAsync(TimeSpan.FromSeconds(5), token)).Value.Should().Be(2);
        (await Read(token)).Outcome.Should().Be(DataCacheProviderOutcome.Cached);
        calls.Should().Be(2);
    }

    private static HybridDataCacheProvider CreateProvider(MsHybrid.HybridCache cache) =>
        new(cache, CreateOptions(), NullLogger<HybridDataCacheProvider>.Instance);

    private static DataCacheProviderRequest Request(string key) => new()
    {
        Key = key,
        InstanceName = "default",
        Tags = ["domain:products"],
        DomainOptions = new DomainCacheOptions
        {
            Domain = "products",
            DataCacheNamespace = "shop-dc",
            DataCacheTtl = TimeSpan.FromMinutes(5)
        }
    };

    // HybridCache elides L2 for the built-in MemoryDistributedCache type.
    private sealed class SharedCache() : Microsoft.Extensions.Caching.Distributed.MemoryDistributedCache(
        Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryDistributedCacheOptions()));

    // Keep real HybridCache reads and writes, pausing just one step in the eviction race.
    private sealed class PausingCache(MsHybrid.HybridCache inner) : MsHybrid.HybridCache
    {
        private string? _marker;
        public bool PauseMarkerRead { get; set; }
        public bool PauseRemoval { get; set; }
        public int Removals { get; private set; }
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask ExpireMarkerAsync(CancellationToken cancellationToken) =>
            inner.RemoveAsync(_marker!, cancellationToken);

        public override async ValueTask<T> GetOrCreateAsync<TState, T>(
            string key, TState state, Func<TState, CancellationToken, ValueTask<T>> factory,
            MsHybrid.HybridCacheEntryOptions? options, IEnumerable<string>? tags, CancellationToken cancellationToken)
        {
            T value = await inner.GetOrCreateAsync(key, state, factory, options, tags, cancellationToken);
            if (PauseMarkerRead && key == _marker)
            {
                PauseMarkerRead = false;
                Paused.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return value;
        }

        public override ValueTask SetAsync<T>(string key, T value, MsHybrid.HybridCacheEntryOptions? options,
            IEnumerable<string>? tags, CancellationToken cancellationToken)
        {
            if (value is true)
                _marker = key;
            return inner.SetAsync(key, value, options, tags, cancellationToken);
        }

        public override async ValueTask RemoveAsync(string key, CancellationToken cancellationToken)
        {
            Removals++;
            if (PauseRemoval)
            {
                PauseRemoval = false;
                Paused.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            await inner.RemoveAsync(key, cancellationToken);
        }

        public override ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken) =>
            inner.RemoveByTagAsync(tag, cancellationToken);
    }

    private static IOptionsMonitor<CacheOrchestratorOptions> CreateOptions()
    {
        IOptionsMonitor<CacheOrchestratorOptions> monitor = Substitute.For<IOptionsMonitor<CacheOrchestratorOptions>>();
        monitor.CurrentValue.Returns(new CacheOrchestratorOptions
        {
            Namespace = "shop",
            DataCacheInstances =
            {
                ["default"] = new(),
                ["secondary"] = new()
            }
        });
        return monitor;
    }

    private static ValueTask<string> Factory(CancellationToken cancellationToken) =>
        ValueTask.FromResult("fresh");
}
