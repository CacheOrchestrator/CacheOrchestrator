namespace CacheOrchestrator.Admin;

// Operation counts cannot reconstruct how several reads were grouped into requests.
internal readonly record struct ServingCounts(double Hits, double Misses, double Stale, double Bypass, double Factory)
{
    public static ServingCounts Estimate(double nonOutputHits, double hits, double misses, double stale, double bypass, double runs)
    {
        if (nonOutputHits == 1)
            return new(hits > 0 && runs == 0 ? 1 : 0, misses > 0 ? 1 : 0, stale > 0 ? 1 : 0,
                bypass > 0 ? 1 : 0, runs > 0 ? 1 : 0);

        // Older producers supplied no request classification. Leave ambiguous traffic in Other.
        return hits + runs > nonOutputHits || hits + misses + stale + bypass > nonOutputHits
            ? default : new(hits, misses, stale, bypass, runs);
    }
}

/// <summary>
/// Shared formulas for Admin live stats: request denominator, layer rates, request shares.
/// </summary>
public static class AdminStatsMath
{
    /// <summary>
    /// Minimum sample size before ratios are considered reliable for UI emphasis.
    /// <list type="bullet">
    /// <item><see cref="AdminLayerDto.LowSample"/> / FC layer: hits+misses on that layer (for rates).</item>
    /// <item><see cref="AdminLayerDto.LowRequestSample"/>: total request denominator (for request shares).</item>
    /// </list>
    /// </summary>
    public const int LowSampleThreshold = 20;

    /// <summary>
    /// Request denominator: prefer Output Cache outcomes (one per OC-managed request);
    /// fall back to data-cache outcomes for data-cache-only traffic, then factory runs (data cache off).
    /// </summary>
    public static long Requests(
        long outputCacheHits,
        long outputCacheMisses,
        long outputCacheBypass,
        long dataCacheHits,
        long dataCacheMisses,
        long dataCacheStale,
        long dataCacheBypass,
        long outputCacheOff = 0,
        long factoryRuns = 0)
    {
        long oc = outputCacheHits + outputCacheMisses + outputCacheBypass + outputCacheOff;
        if (oc > 0)
            return oc;

        long fc = dataCacheHits + dataCacheMisses + dataCacheStale + dataCacheBypass;
        if (fc > 0)
            return fc;

        return factoryRuns;
    }

    /// <summary>Layer hit rate: hits / (hits + misses); null when no layer traffic.</summary>
    public static double? LayerHitRate(long hits, long misses)
    {
        long n = hits + misses;
        return n <= 0 ? null : (double)hits / n;
    }

    /// <summary>Layer miss rate: misses / (hits + misses).</summary>
    public static double? LayerMissRate(long hits, long misses)
    {
        long n = hits + misses;
        return n <= 0 ? null : (double)misses / n;
    }

    /// <summary>Share of total requests: count / requests; null when requests is 0.</summary>
    public static double? Share(long count, long requests) =>
        requests <= 0 ? null : (double)count / requests;

    public static AdminLayerDto BuildOutputCache(
        long hits,
        long misses,
        long bypass,
        long requests,
        long off = 0) =>
        BuildOutputLayer(hits, misses, bypass, requests, off);

    private static double? Ratio(double part, double total) => total > 0 ? part / total : null;

    // Live samples represent fractional counts over the lookback. Round only DTO counters.
    private static long Count(double value) => (long)Math.Round(value);

    private static AdminLayerDto BuildOutputLayer(
        double hits, double misses, double bypass, double requests, double off)
    {
        double layerSample = hits + misses;
        return new AdminLayerDto
        {
            Hits = Count(hits),
            Misses = Count(misses),
            Bypass = Count(bypass),
            Off = Count(off),
            LayerSampleSize = Count(layerSample),
            HitRate = Ratio(hits, layerSample),
            MissRate = Ratio(misses, layerSample),
            HitShare = Ratio(hits, requests),
            MissShare = Ratio(misses, requests),
            BypassShare = Ratio(bypass, requests),
            OffShare = Ratio(off, requests),
            // Rates need enough layer events; shares need enough total requests.
            LowSample = layerSample is > 0 and < LowSampleThreshold,
            LowRequestSample = requests is > 0 and < LowSampleThreshold
        };
    }

    public static AdminDataCacheLayerDto BuildDataCache(
        long hits,
        long misses,
        long stale,
        long bypass,
        long factoryRuns,
        long factoryFailures,
        long requests) =>
        BuildDataCache(hits, misses, stale, bypass, factoryRuns, factoryFailures, requests,
            ServingCounts.Estimate(requests, hits, misses, stale, bypass, factoryRuns));

    private static AdminDataCacheLayerDto BuildDataCache(
        double hits, double misses, double stale, double bypass, double factoryRuns, double factoryFailures,
        double requests, ServingCounts served)
    {
        double layerSample = hits + misses;
        double layerWithStale = hits + misses + stale;
        return new AdminDataCacheLayerDto
        {
            Hits = Count(hits),
            Misses = Count(misses),
            Stale = Count(stale),
            Bypass = Count(bypass),
            FactoryRuns = Count(factoryRuns),
            FactoryFailures = Count(factoryFailures),
            LayerSampleSize = Count(layerSample),
            HitRate = Ratio(hits, layerSample),
            MissRate = Ratio(misses, layerSample),
            StaleRate = Ratio(stale, layerWithStale),
            HitShare = Ratio(served.Hits, requests),
            MissShare = Ratio(served.Misses, requests),
            StaleShare = Ratio(served.Stale, requests),
            BypassShare = Ratio(served.Bypass, requests),
            FactoryShare = Ratio(served.Factory, requests),
            // Layer rates: few FC hit/miss events → unreliable rate (even if many OC hits).
            LowSample = layerSample is > 0 and < LowSampleThreshold,
            // Request shares: reliability follows total request denominator, not layer n.
            LowRequestSample = requests is > 0 and < LowSampleThreshold
        };
    }

    /// <summary>Builds OC+FC DTOs and pipeline shares from raw counters.</summary>
    public static (
        long Requests,
        AdminLayerDto OutputCache,
        AdminDataCacheLayerDto DataCache,
        AdminPipelineDto Pipeline) BuildAll(
        long outputCacheHits,
        long outputCacheMisses,
        long outputCacheBypass,
        long dataCacheHits,
        long dataCacheMisses,
        long dataCacheStale,
        long dataCacheBypass,
        long factoryRuns,
        long factoryFailures,
        long outputCacheOff = 0) =>
        BuildAll(outputCacheHits, outputCacheMisses, outputCacheBypass, dataCacheHits, dataCacheMisses,
            dataCacheStale, dataCacheBypass, factoryRuns, factoryFailures, outputCacheOff, null,
            Requests(outputCacheHits, outputCacheMisses, outputCacheBypass, dataCacheHits, dataCacheMisses,
                dataCacheStale, dataCacheBypass, outputCacheOff, factoryRuns));

    internal static (long Requests, AdminLayerDto OutputCache, AdminDataCacheLayerDto DataCache, AdminPipelineDto Pipeline)
        BuildAll(double outputCacheHits, double outputCacheMisses, double outputCacheBypass,
            double dataCacheHits, double dataCacheMisses, double dataCacheStale, double dataCacheBypass,
            double factoryRuns, double factoryFailures, double outputCacheOff, ServingCounts? observed, double requests)
    {
        ServingCounts served = observed ?? ServingCounts.Estimate(requests - outputCacheHits,
            dataCacheHits, dataCacheMisses, dataCacheStale, dataCacheBypass, factoryRuns);
        AdminLayerDto outputCache = BuildOutputLayer(outputCacheHits, outputCacheMisses, outputCacheBypass, requests, outputCacheOff);
        AdminDataCacheLayerDto dataCache = BuildDataCache(
            dataCacheHits, dataCacheMisses, dataCacheStale, dataCacheBypass, factoryRuns, factoryFailures, requests, served);

        // Auth / no-store bypass is a layer skip reason, not an exclusive serving-mix bucket.
        // Exclusive mix: OC hit + FC fresh hit + factory-served requests (FA run includes stale).
        double ocTraffic = outputCacheHits + outputCacheMisses + outputCacheBypass + outputCacheOff;
        double pipelineBypass = ocTraffic > 0 ? outputCacheBypass : served.Bypass;

        AdminPipelineDto pipeline = new()
        {
            OutputCacheHitShare = outputCache.HitShare,
            DataCacheHitShare = dataCache.HitShare,
            StaleShare = dataCache.StaleShare,
            FactoryShare = dataCache.FactoryShare,
            BypassShare = Ratio(pipelineBypass, requests),
            OtherShare = Ratio(Math.Max(0, requests - outputCacheHits - served.Hits - served.Factory), requests)
        };

        return (Count(requests), outputCache, dataCache, pipeline);
    }

    /// <summary>min / max / mean / stdev over a set of optional ratios (instance breakdown).</summary>
    public static AdminShareSpreadDto? Spread(IEnumerable<double?> values)
    {
        double[] xs = [.. values.Where(v => v is double).Select(v => v!.Value)];
        if (xs.Length == 0)
            return null;

        double min = xs.Min();
        double max = xs.Max();
        double mean = xs.Average();
        double? stdev = null;
        if (xs.Length >= 2)
        {
            double var = xs.Sum(x => (x - mean) * (x - mean)) / xs.Length;
            stdev = Math.Sqrt(var);
        }

        return new AdminShareSpreadDto
        {
            Min = min,
            Max = max,
            Mean = mean,
            Stdev = stdev,
            SampleCount = xs.Length
        };
    }
}

