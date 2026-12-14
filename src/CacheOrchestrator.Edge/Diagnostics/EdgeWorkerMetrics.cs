using CacheOrchestrator.Edge.Invalidation;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Channels;

namespace CacheOrchestrator.Edge.Diagnostics;

/// <summary>One meter per worker so observable callbacks are released when the host is disposed.</summary>
internal sealed class EdgeWorkerMetrics : IDisposable
{
    private readonly ChannelReader<EdgeInvalidationJob> _reader;
    private int _pendingJobs;
    private int _pendingTargets;
    private int _activeTargets;
    private long _oldest = long.MaxValue;

    internal Meter Meter { get; } = new(EdgeMetrics.MeterName);

    public EdgeWorkerMetrics(ChannelReader<EdgeInvalidationJob> reader)
    {
        _reader = reader;
        Meter.CreateObservableGauge("cache_orchestrator.edge.queue.pending",
            () => _reader.Count + (long)Volatile.Read(ref _pendingJobs), "jobs");
        Meter.CreateObservableGauge("cache_orchestrator.edge.queue.pending.oldest", OldestPendingSeconds, "s");
        Meter.CreateObservableGauge("cache_orchestrator.edge.worker.pending.jobs",
            () => Volatile.Read(ref _pendingJobs), "jobs");
        Meter.CreateObservableGauge("cache_orchestrator.edge.worker.pending.targets",
            () => Volatile.Read(ref _pendingTargets), "targets");
        Meter.CreateObservableGauge("cache_orchestrator.edge.worker.active.targets",
            () => Volatile.Read(ref _activeTargets), "targets");
    }

    // The worker is the only writer. Listeners never enumerate its mutable groups or tags.
    public void SetPending(int jobs, int targets, long oldest)
    {
        Volatile.Write(ref _pendingJobs, jobs);
        Volatile.Write(ref _pendingTargets, targets);
        Volatile.Write(ref _oldest, oldest);
    }

    public void StartDelivery() => Interlocked.Increment(ref _activeTargets);

    public void EndDelivery() => Interlocked.Decrement(ref _activeTargets);

    private double OldestPendingSeconds()
    {
        long oldest = Volatile.Read(ref _oldest);
        if (_reader.TryPeek(out EdgeInvalidationJob? first))
            oldest = Math.Min(oldest, first.CreatedAt);
        return oldest == long.MaxValue ? 0 : Stopwatch.GetElapsedTime(oldest).TotalSeconds;
    }

    public void Dispose() => Meter.Dispose();
}
