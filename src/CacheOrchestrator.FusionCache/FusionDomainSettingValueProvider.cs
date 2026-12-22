using CacheOrchestrator.Admin;
using CacheOrchestrator.Configuration;
using System.Text.Json;

namespace CacheOrchestrator.FusionCache;

internal sealed class FusionDomainSettingValueProvider(
    IFusionDomainSettingsProvider settings,
    IDomainCacheOptionsProvider domainOptions)
    : IDomainSettingValueProvider
{
    public bool TryGetValue(string domain, string settingId, out JsonElement value)
    {
        DomainFusionCacheSettings resolved = settings.Get(domain);
        object? current = settingId switch
        {
            "fusionCache.hardTtlSeconds" => resolved.HardTtlSeconds,
            "fusionCache.failSafeSeconds" => resolved.FailSafeSeconds,
            "fusionCache.jitterSeconds" => resolved.JitterSeconds ?? DefaultJitterSeconds(domain, resolved),
            _ => null
        };
        if (current is null)
        {
            value = default;
            return false;
        }

        value = JsonSerializer.SerializeToElement(current);
        return true;
    }

    // Whole seconds, rounded up, so the integer setting never hides an active jitter.
    private int DefaultJitterSeconds(string domain, DomainFusionCacheSettings resolved) =>
        (int)Math.Ceiling(FusionEntryOptionsFactory.DefaultJitter(
            FusionEntryOptionsFactory.EffectiveDuration(
                domainOptions.GetOrCreateDomainOptions(domain).DataCacheTtl,
                TimeSpan.FromSeconds(resolved.HardTtlSeconds ?? 0))).TotalSeconds);
}
