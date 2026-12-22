namespace CacheOrchestrator.FusionCache.Backends;

/// <summary>
/// No-op Fusion L2 registrar (L1 memory only).
/// </summary>
internal sealed class InMemoryFusionCacheBackendRegistrar : IFusionCacheBackendRegistrar
{
    /// <inheritdoc />
    public string Name => "InMemory";

    /// <inheritdoc />
    public void RegisterFusionCache(FusionCacheRegistrationContext context)
    {
        // Each FusionCache instance owns its L1 memory cache.
        // No L2 or backplane for InMemory.
    }

}
