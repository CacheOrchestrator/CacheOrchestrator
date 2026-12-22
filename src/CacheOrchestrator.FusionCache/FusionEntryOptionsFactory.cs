using CacheOrchestrator.Configuration;
using ZiggyCreatures.Caching.Fusion;

namespace CacheOrchestrator.FusionCache;

/// <summary>
/// Builds <see cref="FusionCacheEntryOptions"/> from domain options + Fusion engine settings.
/// </summary>
internal static class FusionEntryOptionsFactory
{
    /// <summary>
    /// Creates Fusion entry options. Data TTL comes from <paramref name="opts"/>;
    /// hard TTL / fail-safe / jitter / factory timeouts come from <paramref name="fusion"/>
    /// (already merged with optional <paramref name="overlay"/> when provided separately).
    /// </summary>
    public static FusionCacheEntryOptions Create(
        DomainCacheOptions opts,
        DomainFusionCacheSettings? fusion = null,
        FusionDomainRuntimeOverride? overlay = null)
    {
        ArgumentNullException.ThrowIfNull(opts);

        TimeSpan hardTtl = overlay?.HardTtl
            ?? SecondsOrDefault(fusion?.HardTtlSeconds, 43200);
        TimeSpan failSafe = overlay?.FailSafe
            ?? SecondsOrDefault(fusion?.FailSafeSeconds, 86400);
        TimeSpan factorySoftTimeout = overlay?.FactorySoftTimeout
            ?? SecondsOrDefault(fusion?.FactorySoftTimeoutSeconds, 1);
        TimeSpan factoryHardTimeout = overlay?.FactoryHardTimeout
            ?? SecondsOrDefault(fusion?.FactoryHardTimeoutSeconds, 5);
        double eagerRefresh = overlay?.EagerRefreshRatio
            ?? fusion?.EagerRefreshRatio
            ?? 0d;
        bool allowBackgroundDistributed = overlay?.AllowBackgroundDistributed
            ?? fusion?.AllowBackgroundDistributed
            ?? true;
        bool allowBackgroundBackplane = overlay?.AllowBackgroundBackplane
            ?? fusion?.AllowBackgroundBackplane
            ?? true;

        // Soft/data duration; cap by hard TTL when hard is shorter (defensive).
        TimeSpan duration = EffectiveDuration(opts.DataCacheTtl, hardTtl);
        TimeSpan jitter = overlay?.Jitter
            ?? (fusion?.JitterSeconds is int seconds ? SecondsOrDefault(seconds, 0) : DefaultJitter(duration));

        // Fail-safe must be explicitly enabled; FailSafeMaxDuration alone is ignored by FusionCache.
        bool failSafeEnabled = failSafe > TimeSpan.Zero;

        FusionCacheEntryOptions o = new()
        {
            // One unit per entry, so an instance can limit its number of entries in memory.
            Size = 1,
            Duration = duration,
            JitterMaxDuration = jitter < TimeSpan.Zero ? TimeSpan.Zero : jitter,
            IsFailSafeEnabled = failSafeEnabled,
            FailSafeMaxDuration = failSafe,
            AllowBackgroundDistributedCacheOperations = allowBackgroundDistributed,
            AllowBackgroundBackplaneOperations = allowBackgroundBackplane,
        };

        if (eagerRefresh is > 0 and < 1)
            o.EagerRefreshThreshold = (float)eagerRefresh;

        TimeSpan soft = factorySoftTimeout < TimeSpan.Zero ? TimeSpan.Zero : factorySoftTimeout;
        TimeSpan hard = factoryHardTimeout < TimeSpan.Zero ? TimeSpan.Zero : factoryHardTimeout;

        if (hard <= TimeSpan.Zero)
            hard = TimeSpan.FromSeconds(5);

        if (soft <= TimeSpan.Zero || soft >= hard)
            soft = TimeSpan.FromMilliseconds(Math.Max(100, hard.TotalMilliseconds * 0.2));

        o.FactorySoftTimeout = soft;
        o.FactoryHardTimeout = hard;

        return o;
    }

    internal static TimeSpan EffectiveDuration(TimeSpan dataTtl, TimeSpan hardTtl) =>
        hardTtl > TimeSpan.Zero && dataTtl > hardTtl ? hardTtl : dataTtl;

    /// <summary>10 % of the effective TTL, at most one minute. A fixed minute would multiply short TTLs.</summary>
    internal static TimeSpan DefaultJitter(TimeSpan duration) =>
        duration <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromTicks(Math.Min(duration.Ticks / 10, TimeSpan.TicksPerMinute));

    private static TimeSpan SecondsOrDefault(int? seconds, int fallback)
    {
        int value = seconds ?? fallback;
        if (value < 0)
            value = 0;
        return TimeSpan.FromSeconds(value);
    }
}
