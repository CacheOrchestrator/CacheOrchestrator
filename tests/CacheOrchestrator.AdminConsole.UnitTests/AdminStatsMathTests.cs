using CacheOrchestrator.Admin;

namespace CacheOrchestrator.AdminConsole.UnitTests;

public class AdminStatsMathTests
{
    [Theory]
    [InlineData(2, 0, 0)]
    [InlineData(1, 1, 1)]
    [InlineData(0, 2, 1)]
    public void TwoReads_OneRequest(int hits, int misses, int factory)
    {
        var result = AdminStatsMath.BuildAll(0, 1, 0, hits, misses, 0, 0, misses, 0);
        Assert.Equal(1, result.Requests);
        Assert.Equal(misses, result.DataCache.FactoryRuns);
        Assert.Equal(factory, result.Pipeline.FactoryShare);
        Assert.Equal(1 - factory, result.Pipeline.DataCacheHitShare);
        Assert.Equal(0, result.Pipeline.OtherShare);
    }

    [Fact]
    public void OutputCacheHitDominates_DataCacheMissShareIsSmallNotOne()
    {
        (long requests, AdminLayerDto outputCache, AdminDataCacheLayerDto dataCache, AdminPipelineDto pipe) =
            AdminStatsMath.BuildAll(
                outputCacheHits: 99, outputCacheMisses: 1, outputCacheBypass: 0,
                dataCacheHits: 0, dataCacheMisses: 1, dataCacheStale: 0, dataCacheBypass: 0,
                factoryRuns: 1, factoryFailures: 0);

        requests.Should().Be(100);
        outputCache.HitShare.Should().BeApproximately(0.99, 0.0001);
        dataCache.MissRate.Should().BeApproximately(1.0, 0.0001);
        dataCache.MissShare.Should().BeApproximately(0.01, 0.0001);
        dataCache.FactoryShare.Should().BeApproximately(0.01, 0.0001);
        pipe.OutputCacheHitShare.Should().BeApproximately(0.99, 0.0001);

        outputCache.LowRequestSample.Should().BeFalse();
        dataCache.LowRequestSample.Should().BeFalse();
        outputCache.LowSample.Should().BeFalse();
        dataCache.LowSample.Should().BeTrue();
    }

    [Fact]
    public void FewRequests_LowRequestSampleOnShares()
    {
        (_, AdminLayerDto outputCache, AdminDataCacheLayerDto dataCache, _) =
            AdminStatsMath.BuildAll(
                outputCacheHits: 5, outputCacheMisses: 2, outputCacheBypass: 0,
                dataCacheHits: 1, dataCacheMisses: 1, dataCacheStale: 0, dataCacheBypass: 0,
                factoryRuns: 1, factoryFailures: 0);

        outputCache.LowRequestSample.Should().BeTrue();
        dataCache.LowRequestSample.Should().BeTrue();
        outputCache.LowSample.Should().BeTrue();
        dataCache.LowSample.Should().BeTrue();
    }

    [Fact]
    public void Pipeline_stale_is_overlay_inside_factory_share()
    {
        (_, _, AdminDataCacheLayerDto dataCache, AdminPipelineDto pipe) =
            AdminStatsMath.BuildAll(
                outputCacheHits: 80, outputCacheMisses: 20, outputCacheBypass: 0,
                dataCacheHits: 10, dataCacheMisses: 5, dataCacheStale: 5, dataCacheBypass: 0,
                factoryRuns: 10, factoryFailures: 5);

        dataCache.StaleShare.Should().BeApproximately(0.05, 0.0001);
        pipe.StaleShare.Should().BeApproximately(0.05, 0.0001);
        pipe.FactoryShare.Should().BeApproximately(0.10, 0.0001);
        pipe.OutputCacheHitShare.Should().BeApproximately(0.80, 0.0001);
        pipe.DataCacheHitShare.Should().BeApproximately(0.10, 0.0001);
        // Exclusive: 80 OC hit + 10 FC hit + 10 FA run = 100
        (pipe.OtherShare ?? 0).Should().BeApproximately(0, 0.0001);
    }

    [Fact]
    public void BothLayersOff_WithFactoryRuns_IsAllFaRun()
    {
        (long requests, AdminLayerDto outputCache, _, AdminPipelineDto pipe) =
            AdminStatsMath.BuildAll(
                outputCacheHits: 0, outputCacheMisses: 0, outputCacheBypass: 0,
                dataCacheHits: 0, dataCacheMisses: 0, dataCacheStale: 0, dataCacheBypass: 0,
                factoryRuns: 50, factoryFailures: 0,
                outputCacheOff: 50);

        requests.Should().Be(50);
        outputCache.Off.Should().Be(50);
        outputCache.OffShare.Should().BeApproximately(1.0, 0.0001);
        pipe.OutputCacheHitShare.Should().BeApproximately(0, 0.0001);
        pipe.DataCacheHitShare.Should().BeApproximately(0, 0.0001);
        pipe.FactoryShare.Should().BeApproximately(1.0, 0.0001);
        (pipe.OtherShare ?? 0).Should().BeApproximately(0, 0.0001);
    }

    [Fact]
    public void AuthBypass_WithFactoryRuns_IsFaRunNotMixBypass()
    {
        (long requests, _, _, AdminPipelineDto pipe) =
            AdminStatsMath.BuildAll(
                outputCacheHits: 0, outputCacheMisses: 0, outputCacheBypass: 100,
                dataCacheHits: 0, dataCacheMisses: 0, dataCacheStale: 0, dataCacheBypass: 100,
                factoryRuns: 100, factoryFailures: 0);

        requests.Should().Be(100);
        pipe.FactoryShare.Should().BeApproximately(1.0, 0.0001);
        pipe.BypassShare.Should().BeApproximately(1.0, 0.0001);
        (pipe.OtherShare ?? 0).Should().BeApproximately(0, 0.0001);
    }

    [Fact]
    public void FusionOnly_FactoryRunsWhenFcOff_UseFactoryAsDenominator()
    {
        (long requests, _, _, AdminPipelineDto pipe) =
            AdminStatsMath.BuildAll(
                outputCacheHits: 0, outputCacheMisses: 0, outputCacheBypass: 0,
                dataCacheHits: 0, dataCacheMisses: 0, dataCacheStale: 0, dataCacheBypass: 0,
                factoryRuns: 25, factoryFailures: 0);

        requests.Should().Be(25);
        pipe.FactoryShare.Should().BeApproximately(1.0, 0.0001);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(9007199254740991L)]
    [InlineData(9007199254740992L)]
    [InlineData(9007199254740993L)]
    public void IntegralCounters_RetainEveryEvent(long count)
    {
        Assert.Equal(count, AdminStatsMath.BuildOutputCache(count, 0, 0, count).Hits);
        var dc = AdminStatsMath.BuildDataCache(count, 0, count, count, count, count, count);
        Assert.Equal(count, dc.LayerSampleSize);
        Assert.Equal(count, dc.FactoryRuns);
        Assert.Equal(count, dc.FactoryFailures);
        Assert.Equal(count, dc.Stale);
        var all = AdminStatsMath.BuildAll(0, count, 0, count, 0, 0, 0, 0, 0);
        Assert.Equal(count, all.Requests);
        Assert.Equal(count, all.DataCache.Hits);
        Assert.Equal(count, all.OutputCache.Misses);
    }
}
