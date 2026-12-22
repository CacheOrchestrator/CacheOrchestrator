using CacheOrchestrator.Configuration;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.Orchestration;
using Microsoft.AspNetCore.OutputCaching;

namespace CacheOrchestrator.OutputCache;

/// <summary>
/// <see cref="IHttpCacheInvalidationSink"/> backed by ASP.NET Core <see cref="IOutputCacheStore"/>.
/// </summary>
internal sealed class OutputCacheInvalidationSink : IConcurrentHttpCacheInvalidationSink, IHttpCacheReach
{
    private readonly IOutputCacheStore _store;
    private readonly IRequestDomainCacheOptions _domains;
    private readonly OutputCacheStoreReach _reach;
    private readonly OutputCacheLateResponseGuard _guard;

    public OutputCacheInvalidationSink(
        IOutputCacheStore store, IRequestDomainCacheOptions domains, OutputCacheStoreReach reach,
        OutputCacheLateResponseGuard guard)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(domains);
        ArgumentNullException.ThrowIfNull(reach);
        _store = store;
        _domains = domains;
        ArgumentNullException.ThrowIfNull(guard);
        _reach = reach;
        _guard = guard;
    }

    /// <inheritdoc />
    public bool? IsShared(string? domain) =>
        domain is not null && !_domains.GetOrCreateDomainOptions(domain).OutputCacheEnabled ? null : _reach.IsShared;

    /// <inheritdoc />
    public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        _guard.Mark(tag);
        return _store.EvictByTagAsync(tag, cancellationToken);
    }
}
