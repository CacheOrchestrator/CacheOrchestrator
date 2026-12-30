using CacheOrchestrator.Cluster;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.Configuration;

/// <summary>Reports cache layouts that need the cluster bus with more than one instance, once at host startup.</summary>
internal sealed class MultiInstanceStartupDiagnostics(
    IOptions<CacheOrchestratorHttpOptions> httpOptions,
    IOptions<CacheOrchestratorOptions> coreOptions,
    IClusterCommandBus bus,
    ILogger<MultiInstanceStartupDiagnostics> logger) : IHostedService
{
    private const string InMemory = "InMemory";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        CacheOrchestratorHttpOptions http = httpOptions.Value;
        CacheOrchestratorOptions core = coreOptions.Value;

        // The namespace is the key prefix in a shared store. Two applications that keep the default
        // read each other's entries and invalidations.
        bool sharedWithoutOwnNamespace =
            (!string.Equals(http.OutputCache.Provider, InMemory, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(http.OutputCache.Namespace))
            || core.DataCacheInstances.Values.Any(static instance =>
                !string.Equals(instance?.Provider ?? InMemory, InMemory, StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(instance?.Namespace));
        if (sharedWithoutOwnNamespace
            && (string.IsNullOrWhiteSpace(core.Namespace) || core.Namespace == new CacheOrchestratorOptions().Namespace))
        {
            logger.LogWarning(
                "A shared cache store is used with the default Namespace '{Namespace}'. " +
                "Another application on the same store with the same value would share entries and invalidations. " +
                "Set Cache:Namespace to a value unique to this application.",
                core.Namespace);
        }

        if (bus.IsEnabled)
            return Task.CompletedTask;

        bool defaultEnabled = http.DomainDefaults.OutputCache?.Enabled ?? true;
        bool usesOutputCache = http.Domains.Count == 0
            ? defaultEnabled
            : http.Domains.Values.Any(domain => domain.OutputCache?.Enabled ?? defaultEnabled);
        if (!usesOutputCache)
            return Task.CompletedTask;

        if (!string.Equals(http.OutputCache.Provider, InMemory, StringComparison.OrdinalIgnoreCase))
        {
            // Each instance only remembers the evictions it ran itself.
            logger.LogWarning(
                "Output Cache provider '{Provider}' is shared, but the cluster bus is off. " +
                "With more than one instance, a response that one instance is still preparing while another invalidates its tags " +
                "can be stored after the eviction and served until its TTL. Add CacheOrchestrator.HttpBus so every instance sees the eviction.",
                http.OutputCache.Provider);
            return Task.CompletedTask;
        }

        string[] shared = [.. core.DataCacheInstances
            .Where(static pair => !string.Equals(pair.Value?.Provider ?? InMemory, InMemory, StringComparison.OrdinalIgnoreCase))
            .Select(static pair => pair.Key)];
        if (shared.Length > 0)
        {
            logger.LogWarning(
                "Data Cache instance(s) {Instances} are shared, but Output Cache is private to each application instance. " +
                "With more than one instance, invalidation leaves old responses in the Output Cache of the others until their TTL. " +
                "Use a shared Output Cache provider, add CacheOrchestrator.HttpBus or disable Output Cache for these domains.",
                string.Join(", ", shared));
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
