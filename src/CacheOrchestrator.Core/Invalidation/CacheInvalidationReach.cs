using CacheOrchestrator.Orchestration;

namespace CacheOrchestrator.Invalidation;

/// <summary>Which application instances an invalidation covered.</summary>
public enum CacheInvalidationReach
{
    /// <summary>
    /// Only this instance was covered. Neither the stores nor a cluster bus connect it to others.
    /// Expected for a single instance and for calls with distribution turned off.
    /// </summary>
    LocalOnly = 0,

    /// <summary>Every server cache layer that the target uses was cleared for all known instances.</summary>
    Distributed = 1,

    /// <summary>
    /// Other instances can still serve the old value from at least one layer. Either one layer is private to each
    /// instance while the other is shared, or a shared store or a cluster peer reported a failure.
    /// </summary>
    Degraded = 2
}

/// <summary>Implemented by data-cache providers that know whether an eviction leaves this process.</summary>
internal interface IDataCacheReach
{
    /// <summary>Whether evictions in the named instance also reach other application instances.</summary>
    bool IsShared(string instanceName);
}

/// <summary>Implemented by Output Cache sinks that know whether an eviction leaves this process.</summary>
internal interface IHttpCacheReach : IHttpCacheInvalidationSink
{
    /// <summary>
    /// Whether evictions also reach other application instances.
    /// <see langword="null"/> when <paramref name="domain"/> does not use Output Cache.
    /// </summary>
    bool? IsShared(string? domain);
}
