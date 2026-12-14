using CacheOrchestrator.Entity;

namespace CacheOrchestrator.Invalidation;

/// <summary>
/// Generic extensions for <see cref="ICacheOrchestratorInvalidator"/> to avoid manual <c>.ToString()</c> calls.
/// </summary>
public static class ICacheOrchestratorInvalidatorExtensions
{
    /// <summary>
    /// Invalidates a single entity using a generic resource id.
    /// A read in progress can cache an older value after eviction.
    /// </summary>
    public static ValueTask<CacheInvalidationResult> InvalidateEntityAsync<TId>(
        this ICacheOrchestratorInvalidator invalidator,
        string domain,
        string entityKind,
        TId resourceId,
        CancellationToken cancellationToken = default) where TId : notnull
    {
        ArgumentNullException.ThrowIfNull(invalidator);
        return invalidator.InvalidateEntityAsync(domain, entityKind, ResourceId.Format(resourceId), cancellationToken);
    }

    /// <summary>
    /// Invalidates many entities using generic resource ids.
    /// Reads in progress can cache older values after eviction.
    /// </summary>
    public static ValueTask<CacheInvalidationResult> InvalidateEntitiesAsync<TId>(
        this ICacheOrchestratorInvalidator invalidator,
        string domain,
        string entityKind,
        IEnumerable<TId> resourceIds,
        CancellationToken cancellationToken = default) where TId : notnull
    {
        ArgumentNullException.ThrowIfNull(invalidator);
        ArgumentNullException.ThrowIfNull(resourceIds);
        return invalidator.InvalidateEntitiesAsync(domain, entityKind, resourceIds.Select(ResourceId.Format), cancellationToken);
    }
}
