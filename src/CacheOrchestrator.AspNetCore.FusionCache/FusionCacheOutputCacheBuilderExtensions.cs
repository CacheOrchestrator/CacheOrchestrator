using CacheOrchestrator.Backends;
using CacheOrchestrator.OutputCache;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ZiggyCreatures.Caching.Fusion;

namespace CacheOrchestrator.DependencyInjection;

/// <summary>Registers FusionCache as an ASP.NET Core Output Cache backend.</summary>
public static class FusionCacheOutputCacheBuilderExtensions
{
    /// <summary>
    /// Makes the <c>FusionCache</c> Output Cache provider available for selection.
    /// </summary>
    /// <param name="builder">The CacheOrchestrator builder.</param>
    /// <param name="cacheName">Name of the FusionCache instance registered by the host for HTTP responses.</param>
    public static ICacheOrchestratorBuilder AddFusionCacheOutputCacheBackend(
        this ICacheOrchestratorBuilder builder, string cacheName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheName);
        return builder.AddOutputCacheBackend(new Registrar(cacheName));
    }

    private sealed class Registrar(string cacheName) : IOutputCacheBackendRegistrar
    {
        public string Name => "FusionCache";

        public void RegisterOutputCache(OutputCacheRegistrationContext context)
        {
            // FusionCache registers its store before ASP.NET Core adds the default store.
            context.Services.AddFusionOutputCache(options => options.CacheName = cacheName);
            context.Services.TryAddSingleton(services =>
                new OutputCacheStoreReach(() => services.GetRequiredService<IFusionCacheProvider>().GetCache(cacheName).HasBackplane));
        }
    }
}
