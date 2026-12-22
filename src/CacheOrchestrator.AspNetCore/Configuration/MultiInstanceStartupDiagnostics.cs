using CacheOrchestrator.Cluster;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.Configuration;

/// <summary>Reports a shared Data Cache next to a private Output Cache once at host startup.</summary>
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
        if (bus.IsEnabled || !string.Equals(http.OutputCache.Provider, InMemory, StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        string[] shared = [.. coreOptions.Value.DataCacheInstances
            .Where(static pair => !string.Equals(pair.Value?.Provider ?? InMemory, InMemory, StringComparison.OrdinalIgnoreCase))
            .Select(static pair => pair.Key)];
        bool defaultEnabled = http.DomainDefaults.OutputCache?.Enabled ?? true;
        bool usesOutputCache = http.Domains.Count == 0
            ? defaultEnabled
            : http.Domains.Values.Any(domain => domain.OutputCache?.Enabled ?? defaultEnabled);
        if (shared.Length > 0 && usesOutputCache)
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
