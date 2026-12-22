using CacheOrchestrator.Configuration;
using CacheOrchestrator.FusionCache;
using ZiggyCreatures.Caching.Fusion;

namespace CacheOrchestrator.FusionCache.UnitTests.Configuration;

public class FusionEntryLifetimeTests
{
    [Fact]
    public void LongDataTtl_DefaultsCapFreshnessWhileKeepingSeparateJitterAndFailSafeHorizon()
    {
        FusionCacheEntryOptions options = FusionEntryOptionsFactory.Create(new DomainCacheOptions
        {
            DataCacheTtl = TimeSpan.FromDays(30)
        });
        options.Duration.Should().Be(TimeSpan.FromHours(12));
        options.JitterMaxDuration.Should().Be(TimeSpan.FromMinutes(1));
        options.IsFailSafeEnabled.Should().BeTrue();
        options.EagerRefreshThreshold.Should().BeNull();
        FusionEntryOptionsFactory.Create(new DomainCacheOptions(), new DomainFusionCacheSettings { EagerRefreshRatio = 0.9 })
            .EagerRefreshThreshold.Should().Be(0.9f);
        options.FailSafeMaxDuration.Should().Be(TimeSpan.FromDays(1));
    }

    [Theory]
    [InlineData(2, null, 200)]
    [InlineData(60, null, 6_000)]
    [InlineData(600, null, 60_000)]
    [InlineData(86_400, null, 60_000)]
    [InlineData(2, 60, 60_000)]
    [InlineData(600, 0, 0)]
    public void Jitter_FollowsTheEffectiveTtlUnlessConfigured(int ttlSeconds, int? configured, int expectedMilliseconds)
    {
        FusionEntryOptionsFactory.Create(
                new DomainCacheOptions { DataCacheTtl = TimeSpan.FromSeconds(ttlSeconds) },
                new DomainFusionCacheSettings { JitterSeconds = configured })
            .JitterMaxDuration.Should().Be(TimeSpan.FromMilliseconds(expectedMilliseconds));
    }

    [Fact]
    public void ExplicitSnapshotPolicy_AllowsThirtyDaysWithoutJitterStaleRetentionOrEarlyRefresh()
    {
        FusionCacheEntryOptions options = FusionEntryOptionsFactory.Create(
            new DomainCacheOptions { DataCacheTtl = TimeSpan.FromDays(30) },
            new DomainFusionCacheSettings
            {
                HardTtlSeconds = 2592000, FailSafeSeconds = 0, JitterSeconds = 0, EagerRefreshRatio = 0
            });
        options.Duration.Should().Be(TimeSpan.FromDays(30));
        options.JitterMaxDuration.Should().Be(TimeSpan.Zero);
        options.IsFailSafeEnabled.Should().BeFalse();
        options.EagerRefreshThreshold.Should().BeNull();
    }
}
