using CacheOrchestrator.Admin;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.Core.UnitTests.Admin;

public class DomainRuntimeOverrideStoreTests
{
    [Fact]
    public void SetVersion_RebuildsDomainOptions_WithNewVersion()
    {
        DomainRuntimeOverrideStore store = new();
        using DomainCacheOptionsProvider provider = CreateProvider(store, new CacheOrchestratorOptions
        {
            Domains =
            {
                ["catalog"] = new()
                {
                    Version = "v1",
                    DataCache = new() { TtlSeconds = 60 }
                }
            }
        });

        DomainCacheOptions before = provider.GetOrCreateDomainOptions("catalog");
        before.Version.Should().Be("v1");
        string hexBefore = before.VersionHex;

        store.SetVersion("catalog", "v2");

        DomainCacheOptions after = provider.GetOrCreateDomainOptions("catalog");
        after.Should().NotBeSameAs(before);
        after.Version.Should().Be("v2");
        after.VersionHex.Should().NotBe(hexBefore);
        after.DataCacheTtl.Should().Be(TimeSpan.FromSeconds(60));
        store.Get("catalog")!.Version.Should().Be("v2");
    }

    [Fact]
    public void PatchSettings_OverridesOnlyProvidedFields()
    {
        DomainRuntimeOverrideStore store = new();
        using DomainCacheOptionsProvider provider = CreateProvider(store, new CacheOrchestratorOptions
        {
            Domains =
            {
                ["catalog"] = new()
                {
                    Version = "v1",
                    DataCache = new() { TtlSeconds = 100 },
                }
            }
        });

        store.PatchSettings("catalog", new DomainSettingsPatch
        {
            DataCacheTtl = TimeSpan.FromSeconds(120)
        });

        DomainCacheOptions opts = provider.GetOrCreateDomainOptions("catalog");
        opts.Version.Should().Be("v1");
        opts.DataCacheTtl.Should().Be(TimeSpan.FromSeconds(120));
    }

    [Fact]
    public void SetVersion_PreservesExistingTtlOverrides()
    {
        DomainRuntimeOverrideStore store = new();
        using DomainCacheOptionsProvider provider = CreateProvider(store, new CacheOrchestratorOptions
        {
            Domains =
            {
                ["catalog"] = new()
                {
                    Version = "v1",
                    DataCache = new() { TtlSeconds = 60 }
                }
            }
        });

        store.PatchSettings("catalog", new DomainSettingsPatch { DataCacheTtl = TimeSpan.FromSeconds(99) });
        store.SetVersion("catalog", "v9");

        DomainCacheOptions opts = provider.GetOrCreateDomainOptions("catalog");
        opts.Version.Should().Be("v9");
        opts.DataCacheTtl.Should().Be(TimeSpan.FromSeconds(99));
    }

    [Fact]
    public void ConfigReload_StillAppliesRuntimeOverlay()
    {
        DomainRuntimeOverrideStore store = new();
        TestOptionsMonitor monitor = new(new CacheOrchestratorOptions
        {
            Domains =
            {
                ["catalog"] = new()
                {
                    Version = "cfg-1",
                    DataCache = new() { TtlSeconds = 10 }
                }
            }
        });
        using DomainCacheOptionsProvider provider = new(
            monitor,
            NullLogger<DomainCacheOptionsProvider>.Instance,
            store);

        store.SetVersion("catalog", "rt-1");
        provider.GetOrCreateDomainOptions("catalog").Version.Should().Be("rt-1");

        monitor.TriggerChange(new CacheOrchestratorOptions
        {
            Domains =
            {
                ["catalog"] = new()
                {
                    Version = "cfg-2",
                    DataCache = new() { TtlSeconds = 20 }
                }
            }
        });

        DomainCacheOptions after = provider.GetOrCreateDomainOptions("catalog");
        after.Version.Should().Be("rt-1", "runtime overlay wins over reloaded config");
        after.DataCacheTtl.Should().Be(TimeSpan.FromSeconds(20));
    }

    private static DomainCacheOptionsProvider CreateProvider(
        IDomainRuntimeOverrideStore store,
        CacheOrchestratorOptions options)
    {
        return new DomainCacheOptionsProvider(
            new TestOptionsMonitor(options),
            NullLogger<DomainCacheOptionsProvider>.Instance,
            store);
    }

    [Fact]
    public async Task ConfigurationReload_WithNewVersion_ClearsThePreviousGeneration()
    {
        CacheOrchestratorOptions Options(string version) => new()
        {
            Domains = { ["catalog"] = new() { Version = version }, ["other"] = new() { Version = "1" } }
        };
        TestOptionsMonitor monitor = new(Options("v1"));
        IDataCacheProvider dataCache =
            Substitute.For<IDataCacheProvider>();
        IHttpCacheInvalidationSink outputCache = Substitute.For<IHttpCacheInvalidationSink>();
        ServiceCollection services = new();
        ServiceProvider? provider = null;
        using DomainCacheOptionsProvider sut = new(
            monitor, NullLogger<DomainCacheOptionsProvider>.Instance, services: new LateServices(() => provider!));
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton(services,
            new DomainSettingsInvalidationCoordinator([], dataCache, sut, outputCache, [],
                NullLogger<DomainSettingsInvalidationCoordinator>.Instance));
        provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions
            .BuildServiceProvider(services);
        sut.GetOrCreateDomainOptions("catalog");
        sut.GetOrCreateDomainOptions("other");

        monitor.TriggerChange(Options("v2"));

        // Otherwise v1 entries stay until their TTL and are served again when the edit is reverted.
        await outputCache.Received(1).EvictByTagAsync(CacheTags.Domain("catalog"), Arg.Any<CancellationToken>());
        await dataCache.Received(1).InvalidateAsync(
            Arg.Is<DataCacheInvalidationRequest>(request =>
                request.InstanceName == "default" && request.Tags.Single() == CacheTags.Domain("catalog")),
            Arg.Any<CancellationToken>());
        await outputCache.DidNotReceive().EvictByTagAsync(CacheTags.Domain("other"), Arg.Any<CancellationToken>());
        await provider.DisposeAsync();
    }

    private sealed class LateServices(Func<IServiceProvider> services) : IServiceProvider
    {
        public object? GetService(Type serviceType) => services().GetService(serviceType);
    }

    private sealed class TestOptionsMonitor : IOptionsMonitor<CacheOrchestratorOptions>
    {
        private event Action<CacheOrchestratorOptions, string?>? _onChange;

        public TestOptionsMonitor(CacheOrchestratorOptions current)
        {
            CurrentValue = current;
        }

        public CacheOrchestratorOptions CurrentValue { get; private set; }
        public CacheOrchestratorOptions Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<CacheOrchestratorOptions, string?> listener)
        {
            _onChange += listener;
            return new Subscription(() => _onChange -= listener);
        }

        public void TriggerChange(CacheOrchestratorOptions newOptions)
        {
            CurrentValue = newOptions;
            _onChange?.Invoke(newOptions, null);
        }

        private sealed class Subscription(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }
}
