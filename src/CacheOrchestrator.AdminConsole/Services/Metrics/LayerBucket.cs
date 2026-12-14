using CacheOrchestrator.Admin;

namespace CacheOrchestrator.AdminConsole.Services.Metrics;

/// <summary>Aggregates HTTP serving outcomes separately from operation counters.</summary>
internal sealed class LayerBucket
{
    public long OutputCacheHits;
    public long OutputCacheMisses;
    public long OutputCacheBypass;
    public long OutputCacheOff;
    public long DataCacheHits;
    public long DataCacheMisses;
    public long DataCacheStale;
    public long DataCacheBypass;
    public long FactoryRuns;
    public long FactoryFailures;
    public long Invalidations;
    public double FactoryDurationSumMs;
    public long FactoryDurationCount;

    public long FailedRequests { get; private set; }
    private bool _classified;
    private long _fresh, _miss, _stale, _bypass, _factory;

    public void RecordResult(bool isOc, string result, string source, long n)
    {
        if (isOc)
        {
            Requests += n;
            RecordServing(source, n);
            switch (result)
            {
                case "hit":
                    OutputCacheHits += n;
                    break;
                case "miss":
                    OutputCacheMisses += n;
                    break;
                case "bypass":
                    OutputCacheBypass += n;
                    break;
                case "off":
                    OutputCacheOff += n;
                    break;
            }
        }
        else
        {
            switch (result)
            {
                case "hit":
                    DataCacheHits += n;
                    break;
                case "miss":
                    DataCacheMisses += n;
                    break;
                case "stale":
                    DataCacheStale += n;
                    break;
                case "bypass":
                    DataCacheBypass += n;
                    break;
            }
        }
    }

    private void RecordServing(string source, long count)
    {
        if (source.Length == 0)
            return;
        _classified = true;
        if (source is "stale" or "fail")
            FailedRequests += count;
        if (source == "dc")
            _fresh += count;
        if (source == "factory")
            _miss += count;
        if (source == "stale")
            _stale += count;
        if (source == "bypass")
            _bypass += count;
        if (source is "direct" or "factory" or "off" or "bypass" or "stale" or "fail")
            _factory += count;
    }

    private ServingCounts Served => _classified
        ? new(_fresh, _miss, _stale, _bypass, _factory)
        : ServingCounts.Estimate(Requests - OutputCacheHits, DataCacheHits, DataCacheMisses,
            DataCacheStale, DataCacheBypass, FactoryRuns);

    public long FactoryRequests => Served.Factory;

    public long Requests { get; private set; }

    public void EstimateLegacyRequests() =>
        Requests = AdminStatsMath.Requests(0, 0, 0, DataCacheHits, DataCacheMisses, DataCacheStale,
            DataCacheBypass, factoryRuns: FactoryRuns);

    public LayerBucket Add(LayerBucket o)
    {
        Requests += o.Requests;
        FailedRequests += o.FailedRequests;
        _classified |= o._classified;
        _fresh += o._fresh;
        _miss += o._miss;
        _stale += o._stale;
        _bypass += o._bypass;
        _factory += o._factory;
        OutputCacheHits += o.OutputCacheHits;
        OutputCacheMisses += o.OutputCacheMisses;
        OutputCacheBypass += o.OutputCacheBypass;
        OutputCacheOff += o.OutputCacheOff;
        DataCacheHits += o.DataCacheHits;
        DataCacheMisses += o.DataCacheMisses;
        DataCacheStale += o.DataCacheStale;
        DataCacheBypass += o.DataCacheBypass;
        FactoryRuns += o.FactoryRuns;
        FactoryFailures += o.FactoryFailures;
        Invalidations += o.Invalidations;
        FactoryDurationSumMs += o.FactoryDurationSumMs;
        FactoryDurationCount += o.FactoryDurationCount;
        return this;
    }

    public (long Requests, AdminLayerDto OutputCache, AdminDataCacheLayerDto DataCache, AdminPipelineDto Pipeline) BuildLayers() =>
        AdminStatsMath.BuildAll(
            OutputCacheHits, OutputCacheMisses, OutputCacheBypass,
            DataCacheHits, DataCacheMisses, DataCacheStale, DataCacheBypass,
            FactoryRuns, FactoryFailures,
            OutputCacheOff, Served, Requests);
}
