namespace CacheOrchestrator.Admin;

internal static class AdminCounterMath
{
    public static long Requests(
        long outputCacheHits,
        long outputCacheMisses,
        long outputCacheBypass,
        long dataCacheHits,
        long dataCacheMisses,
        long dataCacheStale,
        long dataCacheBypass,
        long outputCacheOff,
        long factoryRuns)
    {
        long output = outputCacheHits + outputCacheMisses + outputCacheBypass + outputCacheOff;
        if (output > 0)
            return output;

        long reads = dataCacheHits + dataCacheMisses + dataCacheStale + dataCacheBypass;
        return reads > 0 ? reads : factoryRuns;
    }
}
