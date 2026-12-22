using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.FusionCache.Backends;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ZiggyCreatures.Caching.Fusion;

namespace CacheOrchestrator.FusionCache.UnitTests.DependencyInjection;

public class FusionCacheKeyPrefixRegistrationTests
{
    [Fact]
    public void RegisterNamedInstances_SetsCacheKeyPrefixFromEffectiveNamespace()
    {
        using ServiceProvider sp = BuildProvider(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "myapp",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:pii:Provider"] = "InMemory",
        });

        // Force named cache construction (applies builder CacheKeyPrefix into options).
        IFusionCacheProvider provider = sp.GetRequiredService<IFusionCacheProvider>();
        _ = provider.GetCache("default");
        _ = provider.GetCache("pii");

        IOptionsMonitor<FusionCacheOptions> options = sp.GetRequiredService<IOptionsMonitor<FusionCacheOptions>>();
        options.Get("default").CacheKeyPrefix.Should().Be("myapp-dc:");
        options.Get("pii").CacheKeyPrefix.Should().Be("myapp-dc-pii:");
    }

    [Fact]
    public void RegisterNamedInstances_UsesPerInstanceNamespaceOverride()
    {
        using ServiceProvider sp = BuildProvider(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "myapp",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Namespace"] = "custom-dc",
        });

        _ = sp.GetRequiredService<IFusionCacheProvider>().GetCache("default");

        sp.GetRequiredService<IOptionsMonitor<FusionCacheOptions>>()
            .Get("default")
            .CacheKeyPrefix.Should().Be("custom-dc:");
    }

    [Fact]
    public void RegisterNamedInstances_AppliesDistributedLimitsToValuesAndTags()
    {
        using ServiceProvider sp = BuildProvider(new Dictionary<string, string?>
        {
            ["Cache:DataCacheInstances:default:Provider"] = "Fake",
            ["Cache:Distributed:SoftTimeoutSeconds"] = "3",
            ["Cache:Distributed:HardTimeoutSeconds"] = "4",
        });
        _ = sp.GetRequiredService<IFusionCacheProvider>().GetCache("default");

        FusionCacheOptions options = sp.GetRequiredService<IOptionsMonitor<FusionCacheOptions>>().Get("default");
        foreach (FusionCacheEntryOptions entry in new[] { options.DefaultEntryOptions, options.TagsDefaultEntryOptions })
        {
            entry.DistributedCacheSoftTimeout.Should().Be(TimeSpan.FromSeconds(3));
            entry.DistributedCacheHardTimeout.Should().Be(TimeSpan.FromSeconds(4));
        }
    }

    private sealed class FakeRegistrar : IFusionCacheBackendRegistrar
    {
        public string Name => "Fake";

        public void RegisterFusionCache(FusionCacheRegistrationContext context) { }
    }

    private static ServiceProvider BuildProvider(Dictionary<string, string?> settings)
    {
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        ServiceCollection services = new();
        services.AddLogging();
        services.AddFusionCacheBackend(new FakeRegistrar());
        services.AddCacheOrchestratorFusionCache(config);
        return services.BuildServiceProvider();
    }
}
