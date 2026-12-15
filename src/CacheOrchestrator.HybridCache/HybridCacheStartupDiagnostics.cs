using CacheOrchestrator.Cluster;
using CacheOrchestrator.Orchestration;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.HybridCache;

/// <summary>Warn once when peer invalidation may be needed for HybridCache L1 entries.</summary>
internal sealed class HybridCacheStartupDiagnostics(
    IServiceProvider services,
    ILogger<HybridCacheStartupDiagnostics> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!logger.IsEnabled(LogLevel.Warning))
            return Task.CompletedTask;

        HybridCacheEntryFlags flags = services.GetRequiredService<IOptions<HybridCacheOptions>>()
            .Value.DefaultEntryOptions?.Flags ?? default;
        if ((flags & HybridCacheEntryFlags.DisableLocalCache) == HybridCacheEntryFlags.DisableLocalCache
            || (flags & HybridCacheEntryFlags.DisableDistributedCache) == HybridCacheEntryFlags.DisableDistributedCache)
        {
            return Task.CompletedTask;
        }

        // The built-in in-process distributed cache is not a shared L2. Custom implementations
        // may derive from it, so compare the exact type as the native provider does.
        IDistributedCache? cache = services.GetService<IDistributedCache>();
        if (cache is null || cache.GetType() == typeof(MemoryDistributedCache)
            || services.GetService<IDataCacheProvider>() is not HybridDataCacheProvider)
        {
            return Task.CompletedTask;
        }

        bool enabled = services.GetService<IClusterCommandBus>()?.IsEnabled == true;
        if (enabled && !string.Equals(services.GetService<IClusterMembership>()?.Kind, "Null", StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        logger.LogWarning(
            "HybridCache has a distributed store and {Reason}. If multiple instances share L2, " +
            "another instance can serve stale L1 entries, including footprint markers, until the local TTL expires. " +
            "For prompt refresh, deliver invalidations to every instance via HttpBus with Static or ServiceDiscovery membership, " +
            "or use FusionCache with a backplane.",
            enabled ? "local-only membership (Null)" : "no enabled cluster bus");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
