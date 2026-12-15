using CacheOrchestrator.Edge.Invalidation;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Channels;

namespace CacheOrchestrator.Edge.Diagnostics;

internal static class EdgeMetrics
{
    internal const string MeterName = "CacheOrchestrator.Edge";
    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Queued = Meter.CreateCounter<long>("cache_orchestrator.edge.invalidation.queued");
    private static readonly Counter<long> Purged = Meter.CreateCounter<long>("cache_orchestrator.edge.invalidation.keys");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("cache_orchestrator.edge.invalidation.failures");
    private static readonly Counter<long> Fallbacks = Meter.CreateCounter<long>("cache_orchestrator.edge.tags.fallback");

    private static readonly Histogram<double> Wait = Meter.CreateHistogram<double>("cache_orchestrator.edge.queue.wait", "s");
    private static readonly Histogram<int> Depth = Meter.CreateHistogram<int>("cache_orchestrator.edge.queue.depth", "jobs");
    private static readonly Histogram<double> Oldest = Meter.CreateHistogram<double>("cache_orchestrator.edge.queue.oldest", "s");

    public static void RecordQueueSample(ChannelReader<EdgeInvalidationJob> reader, TimeSpan wait)
    {
        Wait.Record(wait.TotalSeconds);
        if (Depth.Enabled)
            Depth.Record(reader.Count);
        if (Oldest.Enabled && reader.TryPeek(out EdgeInvalidationJob? first))
            Oldest.Record(Stopwatch.GetElapsedTime(first.CreatedAt).TotalSeconds);
    }

    public static void RecordQueued(string instance, string provider, int count) =>
        Queued.Add(count, new("instance", instance), new("provider", provider));

    public static void RecordPurged(string instance, string provider, int count) =>
        Purged.Add(count, new("instance", instance), new("provider", provider));

    public static void RecordFailure(string instance, string provider, string reason) =>
        Failures.Add(1, new("instance", instance), new("provider", provider), new("reason", reason));

    public static void RecordFallback(string domain, string provider) =>
        Fallbacks.Add(1, new("domain", domain), new("provider", provider), new("reason", "header_limit"));
}
