namespace CacheOrchestrator.FusionCache;

internal sealed class FusionProviderCacheEntry<T>
{
    public required T Value { get; init; }

    public required Guid MaterializationId { get; init; }

    /// <summary>
    /// Set when this value was served because a refresh failed or was too slow. FusionCache then keeps the same
    /// object in memory as a valid entry for a while. The mark is local and is not serialized.
    /// </summary>
    internal bool ServedAsFallback { get; set; }
}
