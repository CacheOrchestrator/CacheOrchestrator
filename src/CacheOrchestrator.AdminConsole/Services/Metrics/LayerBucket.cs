using CacheOrchestrator.Admin;

namespace CacheOrchestrator.AdminConsole.Services.Metrics;

/// <summary>Aggregates HTTP serving outcomes separately from operation counters.</summary>
internal sealed class LayerBucket
{
    public double OutputCacheHits;
    public double OutputCacheMisses;
    public double OutputCacheBypass;
    public double OutputCacheOff;
    public double DataCacheHits;
    public double DataCacheMisses;
    public double DataCacheStale;
    public double DataCacheBypass;
    public double FactoryRuns;
    public double FactoryFailures;
    public long Invalidations;
    public double FactoryDurationSumMs;
    public long FactoryDurationCount;

    public double FailedRequests { get; private set; }
    private bool _classified;
    private double _fresh, _miss, _stale, _bypass, _factory;

    public void RecordResult(bool isOc, string result, string source, double n)
    {
        if (isOc)
        {
            Responses += n;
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

    private void RecordServing(string source, double count)
    {
        if (source.Length == 0 || count <= 0)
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
        : ServingCounts.Estimate(Responses - OutputCacheHits, DataCacheHits, DataCacheMisses,
            DataCacheStale, DataCacheBypass, FactoryRuns);

    public long FactoryRequests => (long)Math.Round(Served.Factory);

    public double Responses { get; private set; }
    public long Requests => (long)Math.Round(Responses);

    public void EstimateLegacyRequests(IEnumerable<LayerBucket>? instances = null)
    {
        double reads = DataCacheHits + DataCacheMisses + DataCacheStale + DataCacheBypass;
        Responses = instances?.Sum(bucket => bucket.Responses) ?? (reads > 0 ? reads : FactoryRuns);
    }

    public LayerBucket Add(LayerBucket o)
    {
        Responses += o.Responses;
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
            OutputCacheOff, Served, Responses);
}
