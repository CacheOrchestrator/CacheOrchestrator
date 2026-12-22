using CacheOrchestrator.Cluster;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.Orchestration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Diagnostics;

namespace CacheOrchestrator.Core.UnitTests.Invalidation;

public class CacheOrchestratorInvalidatorTests
{
    private readonly IDataCacheProvider _dataCache = Substitute.For<IDataCacheProvider>();
    private readonly IHttpCacheInvalidationSink _httpCache = Substitute.For<IHttpCacheInvalidationSink>();
    private readonly IDomainCacheOptionsProvider _domainOptionsProvider = Substitute.For<IDomainCacheOptionsProvider>();
    private readonly IOptionsMonitor<CacheOrchestratorOptions> _options = Substitute.For<IOptionsMonitor<CacheOrchestratorOptions>>();
    private readonly List<ICacheInvalidationObserver> _observers = [];
    private readonly CacheOrchestratorInvalidator _sut;

    public CacheOrchestratorInvalidatorTests()
    {
        _dataCache.Name.Returns("FusionCache");

        _domainOptionsProvider
            .GetOrCreateDomainOptions(Arg.Any<string>())
            .Returns(callInfo =>
            {
                string domain = callInfo.Arg<string>();
                return new DomainCacheOptions { Domain = domain, DataCacheInstanceName = "default" };
            });

        _options.CurrentValue.Returns(new CacheOrchestratorOptions
        {
            DataCacheInstances = new Dictionary<string, CacheOrchestratorOptions.DataCacheInstanceOptions>(StringComparer.OrdinalIgnoreCase)
            {
                ["default"] = new(),
                ["pii"] = new()
            }
        });

        _sut = new CacheOrchestratorInvalidator(
            _dataCache,
            _domainOptionsProvider,
            _httpCache,
            _options,
            _observers,
            NullLogger<CacheOrchestratorInvalidator>.Instance);
    }

    [Fact]
    public async Task Observer_warnings_reach_the_result_without_becoming_errors()
    {
        ICacheInvalidationObserver observer = Substitute.For<ICacheInvalidationObserver>();
        observer.OnAfterInvalidateAsync(default!, default!, Arg.Any<CancellationToken>()).ReturnsForAnyArgs(call =>
        {
            call.Arg<CacheInvalidationContext>().Warnings.Add("not matched");
            return ValueTask.CompletedTask;
        });
        _observers.Add(observer);

        CacheInvalidationResult result = await _sut.InvalidateTagsAsync(["custom:1"], TestContext.Current.CancellationToken);

        result.Warnings.Should().Equal("not matched");
        result.Errors.Should().BeEmpty();
        result.Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(CacheInvalidationReach.Distributed, CacheInvalidationReach.Distributed, CacheInvalidationReach.Distributed)]
    [InlineData(CacheInvalidationReach.LocalOnly, CacheInvalidationReach.LocalOnly, CacheInvalidationReach.LocalOnly)]
    [InlineData(CacheInvalidationReach.LocalOnly, CacheInvalidationReach.Distributed, CacheInvalidationReach.Degraded)]
    public void Aggregate_combines_reach_and_ignores_skipped_parts(
        CacheInvalidationReach first, CacheInvalidationReach second, CacheInvalidationReach expected) =>
        CacheInvalidationResult.Aggregate(
        [
            new CacheInvalidationResult("a", ["domain:a"], true, true) { Reach = first },
            CacheInvalidationResult.Skipped("empty"),
            new CacheInvalidationResult("b", ["domain:b"], true, true) { Reach = second }
        ]).Reach.Should().Be(expected);

    // =========================
    // Input validation / skip
    // =========================

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task InvalidateDomainAsync_WhenDomainIsNullOrWhitespace_ReturnsSkipped(string? domain)
    {
        CacheInvalidationResult result =
            await _sut.InvalidateDomainAsync(domain!, TestContext.Current.CancellationToken);

        result.IsSkipped.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
        result.Scope.Should().Be("(skipped)");
        result.Errors.Should().NotBeEmpty();

        await _dataCache.DidNotReceiveWithAnyArgs().InvalidateAsync(
            default!, TestContext.Current.CancellationToken);

        await _httpCache.DidNotReceiveWithAnyArgs()
            .EvictByTagAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // =========================
    // Normal path + result
    // =========================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidationTelemetry_ReportsCountWithoutRawIdentifiers(bool rawTags)
    {
        using var parent = new Activity("test-invalidation").Start();
        Activity? captured = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "CacheOrchestrator",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.Parent == parent && activity.OperationName == "cache.invalidate")
                    captured = activity;
            }
        };
        ActivitySource.AddActivityListener(listener);
        var logger = Substitute.For<ILogger>();
        var factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger(Arg.Any<string>()).Returns(logger);
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var invalidator = new CacheOrchestratorInvalidator(
            _dataCache, _domainOptionsProvider, _httpCache, _options, _observers,
            new Logger<CacheOrchestratorInvalidator>(factory));
        const string id = "opaque-743";
        if (rawTags)
        {
            _dataCache.When(x => x.InvalidateAsync(Arg.Any<DataCacheInvalidationRequest>(), Arg.Any<CancellationToken>()))
                .Do(_ => throw new InvalidOperationException(id));
            _httpCache.When(x => x.EvictByTagAsync(id, Arg.Any<CancellationToken>()))
                .Do(_ => throw new InvalidOperationException(id));
        }
        var token = TestContext.Current.CancellationToken;
        var result = rawTags
            ? await invalidator.InvalidateTagsAsync([id, "other"], token)
            : await invalidator.InvalidateEntityAsync("store", "products", id, token);

        result.Tags.Should().Contain(tag => tag.Contains(id));
        result.Succeeded.Should().Be(!rawTags);
        if (rawTags)
            result.Errors.Should().Contain(error => error.Contains(id));
        captured.Should().NotBeNull();
        captured!.GetTagItem("cache.tag_count").Should().Be(result.Tags.Count);
        captured.TagObjects.Should().NotContain(tag => tag.Value != null && tag.Value.ToString()!.Contains(id));
        string[] logs = logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log")
            .Select(call => $"{call.GetArguments()[2]} {call.GetArguments()[3]}").ToArray();
        logs.Should().NotBeEmpty().And.NotContain(message => message.Contains(id));
    }

    [Fact]
    public async Task InvalidateDomainAsync_CallsFusionAndOutput_AndReturnsSuccess()
    {
        CacheInvalidationResult result =
            await _sut.InvalidateDomainAsync("products", TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.DataCacheSucceeded.Should().BeTrue();
        result.OutputSucceeded.Should().BeTrue();
        result.Scope.Should().Be("products");
        result.Tags.Should().Equal("domain:products");
        result.Errors.Should().BeEmpty();

        await AssertDataInvalidated("default", "domain:products");

        await _httpCache.Received(1).EvictByTagAsync(
            "domain:products",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateDomainAsync_NormalizesDomain()
    {
        CacheInvalidationResult result =
            await _sut.InvalidateDomainAsync("  Product-Catalog  ", TestContext.Current.CancellationToken);

        result.Tags.Should().Equal("domain:product-catalog");
        result.Scope.Should().Be("product-catalog");
    }

    [Fact]
    public async Task InvalidateEntityAsync_EvictsEntityTagOnCorrectInstance()
    {
        CacheInvalidationResult result =
            await _sut.InvalidateEntityAsync("store", "products", "42", TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Tags.Should().Equal("entity:store:products:42");
        result.Scope.Should().Be("store/products/42");

        await AssertDataInvalidated("default", "entity:store:products:42");

        await _httpCache.Received(1).EvictByTagAsync(
            "entity:store:products:42",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateEntitiesAsync_EvictsEachEntityTagOnce()
    {
        CacheInvalidationResult result = await _sut.InvalidateEntitiesAsync(
            "store",
            "products",
            ["42", " 42 ", "7", ""],
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Scope.Should().Be("store/products");
        result.Tags.Should().Equal("entity:store:products:42", "entity:store:products:7");

        await AssertDataInvalidated(
            "default",
            "entity:store:products:42",
            "entity:store:products:7");

        await _httpCache.Received(1).EvictByTagAsync(
            "entity:store:products:42", Arg.Any<CancellationToken>());
        await _httpCache.Received(1).EvictByTagAsync(
            "entity:store:products:7", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateEntityKindAsync_EvictsKindTag()
    {
        CacheInvalidationResult result =
            await _sut.InvalidateEntityKindAsync("store", "products", TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Tags.Should().Equal("entitykind:store:products");
        result.Scope.Should().Be("store/products");

        await AssertDataInvalidated("default", "entitykind:store:products");

        await _httpCache.Received(1).EvictByTagAsync(
            "entitykind:store:products",
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("!!!")]
    [InlineData("---")]
    public async Task InvalidateEntityAsync_WhenEntityKindIsGarbage_ReturnsSkipped(string kind)
    {
        CacheInvalidationResult result =
            await _sut.InvalidateEntityAsync("store", kind, "42", TestContext.Current.CancellationToken);

        result.IsSkipped.Should().BeTrue();
        result.Succeeded.Should().BeFalse();

        await _dataCache.DidNotReceiveWithAnyArgs().InvalidateAsync(
            default!, TestContext.Current.CancellationToken);
        await _httpCache.DidNotReceiveWithAnyArgs()
            .EvictByTagAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateEntityKindAsync_WhenEntityKindIsGarbage_ReturnsSkipped()
    {
        CacheInvalidationResult result =
            await _sut.InvalidateEntityKindAsync("store", "!!!", TestContext.Current.CancellationToken);

        result.IsSkipped.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task InvalidateDomainsAsync_WhenNoDomains_ReturnsSkippedNotSucceeded()
    {
        CacheInvalidationResult result = await _sut.InvalidateDomainsAsync(
            ["", "  "],
            TestContext.Current.CancellationToken);

        result.IsSkipped.Should().BeTrue();
        result.Succeeded.Should().BeFalse();
        result.Scope.Should().Be("(skipped)");
    }

    [Fact]
    public async Task InvalidateDomainsAsync_InvalidatesEachDomain()
    {
        CacheInvalidationResult result = await _sut.InvalidateDomainsAsync(
            ["products", "catalog"],
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Tags.Should().BeEquivalentTo(["domain:products", "domain:catalog"]);
        result.Parts.Should().HaveCount(2);
        result.Parts.Select(part => part.Scope).Should().Equal("products", "catalog");

        await AssertDataInvalidated("default", "domain:products");
        await AssertDataInvalidated("default", "domain:catalog");
    }

    [Fact]
    public async Task InvalidateTagsAsync_UsesBatchCapabilityAcrossNamedInstances()
    {
        IDataCacheProvider provider = Substitute.For<IDataCacheProvider, IDataCacheBatchInvalidator>();
        provider.Name.Returns("BatchProvider");
        IDataCacheBatchInvalidator batch = (IDataCacheBatchInvalidator)provider;
        batch.InvalidateBatchAsync(Arg.Any<IReadOnlyList<DataCacheInvalidationRequest>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
        CacheOrchestratorInvalidator sut = new(
            provider,
            _domainOptionsProvider,
            _httpCache,
            _options,
            _observers,
            NullLogger<CacheOrchestratorInvalidator>.Instance);

        CacheInvalidationResult result = await sut.InvalidateTagsAsync(
            ["domain:products", "entitykind:products:items"],
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        await batch.Received(1).InvalidateBatchAsync(
            Arg.Is<IReadOnlyList<DataCacheInvalidationRequest>>(requests =>
                requests.Count == 2
                && requests.Select(request => request.InstanceName).SequenceEqual(new[] { "default", "pii" })
                && requests.All(request => request.Tags.Count == 2)),
            Arg.Any<CancellationToken>());
        await provider.DidNotReceiveWithAnyArgs().InvalidateAsync(
            default!,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task InvalidateTagsAsync_EvictsOnAllFusionInstances()
    {
        CacheInvalidationResult result =
            await _sut.InvalidateTagsAsync(["custom:tag"], TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Tags.Should().Equal("custom:tag");

        await AssertDataInvalidated("default", "custom:tag");
        await AssertDataInvalidated("pii", "custom:tag");
        await _httpCache.Received(1).EvictByTagAsync("custom:tag", Arg.Any<CancellationToken>());
    }

    // =========================
    // Per-domain FC instance routing
    // =========================

    [Fact]
    public async Task InvalidateDomainAsync_RoutesToCorrectFusionInstance()
    {
        _domainOptionsProvider
            .GetOrCreateDomainOptions("users")
            .Returns(new DomainCacheOptions { Domain = "users", DataCacheInstanceName = "pii" });

        await _sut.InvalidateDomainAsync("users", TestContext.Current.CancellationToken);

        await AssertDataInvalidated("pii", "domain:users");

        await AssertDataNotInvalidated("default");
    }

    // =========================
    // Resilience + partial result
    // =========================

    [Fact]
    public async Task InvalidateDomainAsync_WhenFusionCacheThrows_StillCallsOutputCache_AndReportsPartial()
    {
        _dataCache
            .When(x => x.InvalidateAsync(
                Arg.Any<DataCacheInvalidationRequest>(),
                Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("Fusion failed"));

        CacheInvalidationResult result =
            await _sut.InvalidateDomainAsync("products", TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.DataCacheSucceeded.Should().BeFalse();
        result.OutputSucceeded.Should().BeTrue();
        result.Errors.Should().Contain(e => e.Contains("Fusion", StringComparison.OrdinalIgnoreCase));

        await _httpCache.Received(1).EvictByTagAsync(
            "domain:products",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateDomainAsync_WhenOutputCacheThrows_StillCallsFusionCache_AndReportsPartial()
    {
        _httpCache
            .When(x => x.EvictByTagAsync(
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("OutputCache failed"));

        CacheInvalidationResult result =
            await _sut.InvalidateDomainAsync("products", TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.DataCacheSucceeded.Should().BeTrue();
        result.OutputSucceeded.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("OutputCache", StringComparison.OrdinalIgnoreCase));

        await AssertDataInvalidated("default", "domain:products");
    }

    [Fact]
    public async Task InvalidateDomainAsync_WhenBothThrow_DoesNotPropagateException()
    {
        _dataCache
            .When(x => x.InvalidateAsync(
                Arg.Any<DataCacheInvalidationRequest>(),
                Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("Fusion failed"));

        _httpCache
            .When(x => x.EvictByTagAsync(
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("OutputCache failed"));

        CacheInvalidationResult result =
            await _sut.InvalidateDomainAsync("products", TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeFalse();
        result.Errors.Count.Should().BeGreaterThanOrEqualTo(2);
    }

    // =========================
    // Observers
    // =========================

    [Fact]
    public async Task InvalidateDomainAsync_NotifiesObservers_BeforeAndAfter()
    {
        ICacheInvalidationObserver observer = Substitute.For<ICacheInvalidationObserver>();
        _observers.Add(observer);

        CacheInvalidationResult result =
            await _sut.InvalidateDomainAsync("products", TestContext.Current.CancellationToken);

        await observer.Received(1).OnBeforeInvalidateAsync(
            Arg.Is<CacheInvalidationContext>(c =>
                c.Kind == CacheInvalidationKind.Domain
                && c.Scope == "products"
                && c.Origin == CacheInvalidationOrigin.Local
                && c.Tags.SequenceEqual(new[] { "domain:products" })),
            Arg.Any<CancellationToken>());

        await observer.Received(1).OnAfterInvalidateAsync(
            Arg.Any<CacheInvalidationContext>(),
            Arg.Is<CacheInvalidationResult>(r => r.Succeeded && r.Scope == "products"),
            Arg.Any<CancellationToken>());

        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task InvalidateDomainAsync_InRemoteClusterScope_ExposesRemoteOriginToObservers()
    {
        ICacheInvalidationObserver observer = Substitute.For<ICacheInvalidationObserver>();
        _observers.Add(observer);

        using (ClusterCommandScope.EnterRemote())
        {
            await _sut.InvalidateDomainAsync("products", TestContext.Current.CancellationToken);
        }

        await observer.Received(1).OnAfterInvalidateAsync(
            Arg.Is<CacheInvalidationContext>(context =>
                context.Origin == CacheInvalidationOrigin.RemoteCluster),
            Arg.Any<CacheInvalidationResult>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateDomainAsync_WhenObserverThrows_StillCompletesInvalidation()
    {
        ICacheInvalidationObserver observer = Substitute.For<ICacheInvalidationObserver>();
        observer
            .When(o => o.OnBeforeInvalidateAsync(Arg.Any<CacheInvalidationContext>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("observer boom"));
        observer.When(o => o.OnAfterInvalidateAsync(Arg.Any<CacheInvalidationContext>(),
                Arg.Any<CacheInvalidationResult>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw new TimeoutException("private details"));
        _observers.Add(observer);

        CacheInvalidationResult result =
            await _sut.InvalidateDomainAsync("products", TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Should().Contain("TimeoutException").And.NotContain("private details");
        await AssertDataInvalidated("default", "domain:products");
    }

    [Fact]
    public async Task InvalidateDomainsAsync_NotifiesObserversWithDomainsKind()
    {
        ICacheInvalidationObserver observer = Substitute.For<ICacheInvalidationObserver>();
        _observers.Add(observer);

        CacheInvalidationResult result = await _sut.InvalidateDomainsAsync(
            ["products", "catalog"],
            TestContext.Current.CancellationToken);

        result.Succeeded.Should().BeTrue();

        await observer.Received(1).OnBeforeInvalidateAsync(
            Arg.Is<CacheInvalidationContext>(c =>
                c.Kind == CacheInvalidationKind.Domains
                && c.Tags.Contains("domain:products")
                && c.Tags.Contains("domain:catalog")),
            Arg.Any<CancellationToken>());

        await observer.Received(1).OnAfterInvalidateAsync(
            Arg.Is<CacheInvalidationContext>(c => c.Kind == CacheInvalidationKind.Domains),
            Arg.Is<CacheInvalidationResult>(r => r.Succeeded),
            Arg.Any<CancellationToken>());

        await observer.DidNotReceive().OnBeforeInvalidateAsync(
            Arg.Is<CacheInvalidationContext>(c => c.Kind == CacheInvalidationKind.Domain),
            Arg.Any<CancellationToken>());
        await observer.DidNotReceive().OnAfterInvalidateAsync(
            Arg.Is<CacheInvalidationContext>(c => c.Kind == CacheInvalidationKind.Domain),
            Arg.Any<CacheInvalidationResult>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Bulk_output_eviction_bounds_calls_and_reports_all_errors_in_tag_order()
    {
        var sink = new ConcurrentSink();
        var sut = new CacheOrchestratorInvalidator(_dataCache, _domainOptionsProvider, sink, _options,
            _observers, NullLogger<CacheOrchestratorInvalidator>.Instance);
        string[] tags = Enumerable.Range(1, 100).Select(i => $"item-{i}").ToArray();
        var token = TestContext.Current.CancellationToken;
        var pending = sut.InvalidateTagsAsync(tags, token);
        await sink.Full.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        sink.Attempts.Should().Be(8);
        sink.Release.SetResult();

        var result = await pending;
        result.OutputSucceeded.Should().BeFalse();
        result.DataCacheSucceeded.Should().BeTrue();
        result.Errors.Should().Equal("OutputCache tag 'item-2': failed", "OutputCache tag 'item-90': failed");
        sink.Attempts.Should().Be(100);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Slow_data_cache_does_not_prevent_eviction_of_the_in_memory_output_cache(bool shared, bool expected)
    {
        var output = new ReachSink(shared);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _dataCache.InvalidateAsync(Arg.Any<DataCacheInvalidationRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            source.Cancel();
            return ValueTask.FromCanceled(source.Token);
        });
        var sut = new CacheOrchestratorInvalidator(_dataCache, _domainOptionsProvider, output, _options,
            _observers, NullLogger<CacheOrchestratorInvalidator>.Instance);

        CacheInvalidationResult result = await sut.InvalidateEntityAsync("store", "products", "42", source.Token);

        result.DataCacheSucceeded.Should().BeFalse();
        result.OutputSucceeded.Should().Be(expected);
        output.Evicted.Should().Equal(expected ? ["entity:store:products:42"] : Array.Empty<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bulk_output_cancellation_stops_new_work_and_summarizes_outstanding_tags(bool before)
    {
        var sink = new ConcurrentSink();
        var sut = new CacheOrchestratorInvalidator(_dataCache, _domainOptionsProvider, sink, _options,
            _observers, NullLogger<CacheOrchestratorInvalidator>.Instance);
        var token = TestContext.Current.CancellationToken;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (before)
            source.Cancel();
        var pending = sut.InvalidateTagsAsync(Enumerable.Range(1, 1000).Select(i => $"item-{i}").ToArray(), source.Token);
        if (!before)
        {
            await sink.Full.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            source.Cancel();
        }

        var result = await pending;
        int started = before ? 0 : 8;
        sink.Attempts.Should().Be(started);
        result.OutputSucceeded.Should().BeFalse();
        result.Errors.Should().Equal($"OutputCache eviction canceled: {started} interrupted, {1000 - started} not started.");
    }

    [Fact]
    public async Task Serial_output_cancellation_preserves_earlier_errors_and_skips_remaining_tags()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _httpCache.EvictByTagAsync("one", source.Token).Returns(ValueTask.FromException(new InvalidOperationException("failed")));
        _httpCache.EvictByTagAsync("two", source.Token).Returns(_ =>
        {
            source.Cancel();
            return ValueTask.CompletedTask;
        });

        var result = await _sut.InvalidateTagsAsync(["one", "two", "three"], source.Token);
        result.OutputSucceeded.Should().BeFalse();
        result.Errors.Should().Equal("OutputCache tag 'one': failed", "OutputCache eviction canceled: 0 interrupted, 1 not started.");
        await _httpCache.DidNotReceive().EvictByTagAsync("three", Arg.Any<CancellationToken>());
    }

    private sealed class ReachSink(bool shared) : IHttpCacheReach
    {
        public List<string> Evicted { get; } = [];

        public bool? IsShared(string? domain) => shared;

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Evicted.Add(tag);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ConcurrentSink : IConcurrentHttpCacheInvalidationSink
    {
        public readonly TaskCompletionSource Full = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Attempts;

        public async ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Attempts) == 8)
                Full.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (tag is "item-2" or "item-90")
                throw new InvalidOperationException("failed");
        }
    }

    private async Task AssertDataInvalidated(string instanceName, params string[] tags)
    {
        await _dataCache.Received(1).InvalidateAsync(
            Arg.Is<DataCacheInvalidationRequest>(request =>
                request.InstanceName == instanceName && request.Tags.SequenceEqual(tags)),
            Arg.Any<CancellationToken>());
    }

    private async Task AssertDataNotInvalidated(string instanceName)
    {
        await _dataCache.DidNotReceive().InvalidateAsync(
            Arg.Is<DataCacheInvalidationRequest>(request => request.InstanceName == instanceName),
            Arg.Any<CancellationToken>());
    }
}
