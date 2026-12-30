using CacheOrchestrator.Admin;

namespace CacheOrchestrator.AdminConsole.Services.Hints;

/// <summary>
/// Read-only facts for hint rules. Rules must not call HTTP or PromQL; only this model.
/// </summary>
public sealed class HintEvaluationContext
{
    public required DateTimeOffset NowUtc { get; init; }

    /// <summary>Domain under evaluation (domain-scoped rules).</summary>
    public AdminDomainStatsDto? Domain { get; init; }

    /// <summary>Endpoint under evaluation (endpoint-scoped rules).</summary>
    public AdminEndpointStatsDto? Endpoint { get; init; }

    /// <summary>Effective config for <see cref="Domain"/> (or endpoint's configured domain).</summary>
    public AdminDomainConfigDto? Config { get; init; }

    /// <summary>All domain configs by name (rarely needed in declarative paths).</summary>
    public IReadOnlyDictionary<string, AdminDomainConfigDto> ConfigByName { get; init; } =
        new Dictionary<string, AdminDomainConfigDto>(StringComparer.Ordinal);

    /// <summary>
    /// Resolves a dotted path used by declarative rules (e.g. <c>domain.dataCache.factoryShare</c>).
    /// Returns <see langword="null"/> when missing (comparisons treat null as not matching).
    /// </summary>
    public object? ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string[] parts = path.Trim().Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return null;

        object? current = parts[0].ToLowerInvariant() switch
        {
            "domain" => Domain,
            "endpoint" => Endpoint,
            "config" => Config,
            "now" => NowUtc,
            _ => null
        };

        if (current is null)
            return null;

        if (parts.Length == 1)
            return current;

        // "now" has no members.
        if (parts[0].Equals("now", StringComparison.OrdinalIgnoreCase))
            return null;

        for (int i = 1; i < parts.Length && current is not null; i++)
            current = ResolveMember(current, parts[i]);

        return current;
    }

    private static object? ResolveMember(object target, string name)
    {
        // Computed helpers on domain
        if (target is AdminDomainStatsDto domain)
        {
            if (name.Equals("hasSchedule", StringComparison.OrdinalIgnoreCase))
            {
                return !string.IsNullOrEmpty(domain.SchedulePhase)
                    && !string.Equals(domain.SchedulePhase, "n/a", StringComparison.OrdinalIgnoreCase);
            }

            if (name.Equals("factoryFailureRate", StringComparison.OrdinalIgnoreCase))
            {
                return domain.DataCache.FactoryRuns > 0
                    ? (double)domain.DataCache.FactoryFailures / domain.DataCache.FactoryRuns
                    : null;
            }

            if (name.Equals("invalidationShare", StringComparison.OrdinalIgnoreCase))
            {
                return domain.Requests > 0
                    ? (double)domain.Invalidations / domain.Requests
                    : null;
            }
        }

        if (target is AdminEndpointStatsDto ep)
        {
            if (name.Equals("factoryFailureRate", StringComparison.OrdinalIgnoreCase))
            {
                return ep.DataCache.FactoryRuns > 0
                    ? (double)ep.DataCache.FactoryFailures / ep.DataCache.FactoryRuns
                    : null;
            }
        }

        if (target is AdminDomainConfigDto config)
        {
            if (name.Equals("hasSchedule", StringComparison.OrdinalIgnoreCase))
            {
                return config.ScheduledUpdateUtc is not null
                    || (!string.IsNullOrEmpty(config.SchedulePhase)
                        && !string.Equals(config.SchedulePhase, "n/a", StringComparison.OrdinalIgnoreCase));
            }

            if (name.Equals("holdAgeHours", StringComparison.OrdinalIgnoreCase))
            {
                if (config.ScheduledUpdateUtc is not DateTimeOffset scheduled)
                    return null;
                return (DateTimeOffset.UtcNow - scheduled).TotalHours;
            }
            if (name.Equals("clientTtlOverOutputRatio", StringComparison.OrdinalIgnoreCase))
            {
                if (config.OutputCacheTtlSeconds <= 0)
                    return null;
                return (double)config.ClientTtlSeconds / config.OutputCacheTtlSeconds;
            }
            if (name.Equals("clientTtlCannotRamp", StringComparison.OrdinalIgnoreCase))
            {
                return config.ClientTtlSeconds > 0
                    && config.ClientTtlMinSeconds >= config.ClientTtlSeconds;
            }
        }

        if (target is AdminDataCacheLayerDto dataCache)
        {
            if (name.Equals("factoryFailureRate", StringComparison.OrdinalIgnoreCase))
                return dataCache.FactoryRuns > 0 ? (double)dataCache.FactoryFailures / dataCache.FactoryRuns : null;
        }

        System.Reflection.PropertyInfo? prop = target.GetType()
            .GetProperties()
            .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (prop is null)
            return null;

        return prop.GetValue(target);
    }
}
