namespace CacheOrchestrator.OutputCache;

/// <summary>Tells whether the selected Output Cache store is visible to other application instances.</summary>
internal sealed class OutputCacheStoreReach(Func<bool> isShared)
{
    /// <summary>Whether an eviction also applies to other instances.</summary>
    public bool IsShared => isShared();
}
