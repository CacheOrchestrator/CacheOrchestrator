using CacheOrchestrator.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;

namespace CacheOrchestrator.FusionCache;

/// <summary>
/// Reads <c>Cache:DomainDefaults:FusionCache</c> and <c>Cache:Domains:{name}:FusionCache</c>,
/// then merges Admin runtime overlays from <see cref="IFusionDomainRuntimeOverrideStore"/>.
/// The values are copied when the validated root options change, so a rejected reload does not reach them.
/// </summary>
internal sealed class FusionDomainSettingsProvider : IFusionDomainSettingsProvider
{
    private readonly IConfiguration _configuration;
    private readonly IFusionDomainRuntimeOverrideStore _runtimeOverrides;
    private readonly string _configSection;
    private readonly IOptionsMonitor<CacheOrchestratorOptions> _options;
    private Generation _generation;

    public FusionDomainSettingsProvider(
        IConfiguration configuration,
        IOptionsMonitor<CacheOrchestratorOptions> options,
        IFusionDomainRuntimeOverrideStore? runtimeOverrides = null,
        string configSection = "Cache")
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);

        _configuration = configuration;
        _runtimeOverrides = runtimeOverrides ?? NullFusionDomainRuntimeOverrideStore.Instance;
        _configSection = string.IsNullOrWhiteSpace(configSection) ? "Cache" : configSection;
        _options = options;
        _generation = Capture(options.CurrentValue);
    }

    /// <summary>FusionCache settings that belong to one accepted root configuration.</summary>
    private sealed record Generation(CacheOrchestratorOptions Accepted, IConfiguration Settings)
    {
        public ConcurrentDictionary<string, CachedSettings> Cache { get; } = new(StringComparer.Ordinal);
    }

    private Generation Current()
    {
        CacheOrchestratorOptions accepted = _options.CurrentValue;
        Generation generation = Volatile.Read(ref _generation);
        if (ReferenceEquals(generation.Accepted, accepted))
            return generation;
        generation = Capture(accepted);
        Volatile.Write(ref _generation, generation);
        return generation;
    }

    private Generation Capture(CacheOrchestratorOptions accepted) =>
        new(accepted, new ConfigurationBuilder()
            .AddInMemoryCollection(_configuration.GetSection(_configSection).AsEnumerable()
                .Where(static pair => pair.Value is not null
                    && pair.Key.Contains(":FusionCache:", StringComparison.OrdinalIgnoreCase)))
            .Build());

    private sealed class CachedSettings
    {
        public required DomainFusionCacheSettings Settings { get; init; }
        public required int OverrideStamp { get; init; }
    }

    /// <inheritdoc />
    public DomainFusionCacheSettings Get(string domain)
    {
        domain = DomainName.Normalize(domain);
        int overrideStamp = _runtimeOverrides.GetStamp(domain);
        Generation generation = Current();
        if (generation.Cache.TryGetValue(domain, out CachedSettings? cached)
            && cached.OverrideStamp == overrideStamp)
        {
            return cached.Settings;
        }

        DomainFusionCacheSettings settings = CreateSettings(domain, generation.Settings);
        generation.Cache[domain] = new CachedSettings
        {
            Settings = settings,
            OverrideStamp = overrideStamp
        };
        return settings;
    }

    private DomainFusionCacheSettings CreateSettings(string domain, IConfiguration configuration)
    {
        DomainFusionCacheSettings defaults = BindSection(configuration, $"{_configSection}:DomainDefaults:FusionCache");
        DomainFusionCacheSettings specific = BindSection(configuration, $"{_configSection}:Domains:{domain}:FusionCache");
        FusionDomainRuntimeOverride? overlay = _runtimeOverrides.Get(domain);

        static T Pick<T>(T? specific, T? global, T fallback) where T : struct =>
            specific ?? global ?? fallback;

        static TimeSpan FromSecondsOrOverlay(TimeSpan? overlay, int? specific, int? global, int fallbackSeconds)
        {
            if (overlay is { } o)
                return o < TimeSpan.Zero ? TimeSpan.Zero : o;
            int seconds = Pick(specific, global, fallbackSeconds);
            if (seconds < 0)
                seconds = 0;
            return TimeSpan.FromSeconds(seconds);
        }

        TimeSpan hardTtl = FromSecondsOrOverlay(overlay?.HardTtl, specific.HardTtlSeconds, defaults.HardTtlSeconds, 43200);
        TimeSpan failSafe = FromSecondsOrOverlay(overlay?.FailSafe, specific.FailSafeSeconds, defaults.FailSafeSeconds, 86400);
        // Without an explicit value the jitter follows each domain's effective TTL (FusionEntryOptionsFactory).
        TimeSpan? jitter = overlay?.Jitter is null && (specific.JitterSeconds ?? defaults.JitterSeconds) is null
            ? null
            : FromSecondsOrOverlay(overlay?.Jitter, specific.JitterSeconds, defaults.JitterSeconds, 0);
        TimeSpan factorySoft = FromSecondsOrOverlay(
            overlay?.FactorySoftTimeout, specific.FactorySoftTimeoutSeconds, defaults.FactorySoftTimeoutSeconds, 1);
        TimeSpan factoryHard = FromSecondsOrOverlay(
            overlay?.FactoryHardTimeout, specific.FactoryHardTimeoutSeconds, defaults.FactoryHardTimeoutSeconds, 5);

        return new DomainFusionCacheSettings
        {
            HardTtlSeconds = ToNonNegSeconds(hardTtl),
            FailSafeSeconds = ToNonNegSeconds(failSafe),
            EagerRefreshRatio = overlay?.EagerRefreshRatio
                ?? Pick(specific.EagerRefreshRatio, defaults.EagerRefreshRatio, 0d),
            JitterSeconds = jitter is { } j ? ToNonNegSeconds(j) : null,
            FactorySoftTimeoutSeconds = ToNonNegSeconds(factorySoft),
            FactoryHardTimeoutSeconds = ToNonNegSeconds(factoryHard),
            AllowBackgroundDistributed = overlay?.AllowBackgroundDistributed
                ?? Pick(specific.AllowBackgroundDistributed, defaults.AllowBackgroundDistributed, true),
            AllowBackgroundBackplane = overlay?.AllowBackgroundBackplane
                ?? Pick(specific.AllowBackgroundBackplane, defaults.AllowBackgroundBackplane, true),
        };
    }

    private static DomainFusionCacheSettings BindSection(IConfiguration configuration, string path)
    {
        DomainFusionCacheSettings settings = new();
        configuration.GetSection(path).Bind(settings);
        return settings;
    }

    private static int ToNonNegSeconds(TimeSpan value)
    {
        double seconds = value.TotalSeconds;
        if (seconds <= 0)
            return 0;
        if (seconds >= int.MaxValue)
            return int.MaxValue;
        return (int)Math.Round(seconds);
    }
}
