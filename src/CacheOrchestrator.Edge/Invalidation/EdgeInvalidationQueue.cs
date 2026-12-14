using System.Diagnostics;
using System.Threading.Channels;
using CacheOrchestrator.Edge.Configuration;
using CacheOrchestrator.Edge.Diagnostics;
using Microsoft.Extensions.Options;
using CacheOrchestrator.Edge.Providers;

namespace CacheOrchestrator.Edge.Invalidation;

/// <summary>One provider-neutral invalidation job containing only opaque projected tags.</summary>
public sealed class EdgeInvalidationJob
{
    /// <summary>Creates a job and copies its tags for safe queue ownership.</summary>
    public EdgeInvalidationJob(EdgeInvalidationTarget target, IReadOnlyList<string> tags)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(tags);
        Target = target;
        Tags = Array.AsReadOnly(tags.ToArray());
    }

    /// <summary>The original routing and credentials snapshot.</summary>
    public EdgeInvalidationTarget Target { get; }
    internal long CreatedAt { get; } = Stopwatch.GetTimestamp();
    /// <summary>The target's logical instance.</summary>
    public string InstanceName => Target.InstanceName;
    /// <summary>The target's provider.</summary>
    public string ProviderName => Target.ProviderName;
    /// <summary>Copied opaque projected tags.</summary>
    public IReadOnlyList<string> Tags { get; }
}

/// <summary>Queue boundary for edge invalidation; replace it to use a durable outbox.</summary>
public interface IEdgeInvalidationQueue
{
    /// <summary>Enqueues one invalidation job without performing provider network I/O.</summary>
    /// <exception cref="TimeoutException">The configured wait for space elapsed without accepting the job.</exception>
    ValueTask EnqueueAsync(EdgeInvalidationJob job, CancellationToken cancellationToken);
}

internal sealed class EdgeInvalidationChannel
{
    public EdgeInvalidationChannel(int capacity)
    {
        Capacity = capacity;
        Channel = System.Threading.Channels.Channel.CreateBounded<EdgeInvalidationJob>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public int Capacity { get; }
    public Channel<EdgeInvalidationJob> Channel { get; }
}

internal sealed class ChannelEdgeInvalidationQueue : IEdgeInvalidationQueue
{
    private readonly EdgeInvalidationChannel _channel;

    private readonly IOptionsMonitor<CacheOrchestratorEdgeOptions> _options;

    public ChannelEdgeInvalidationQueue(EdgeInvalidationChannel channel, IOptionsMonitor<CacheOrchestratorEdgeOptions> options)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
        _options = options;
    }

    public async ValueTask EnqueueAsync(EdgeInvalidationJob job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long start = Stopwatch.GetTimestamp();
        Channel<EdgeInvalidationJob> channel = _channel.Channel;
        try
        {
            if (channel.Writer.TryWrite(job))
                return;
            int seconds = _options.CurrentValue.EdgeQueue.EnqueueTimeoutSeconds;
            if (seconds == 0)
            {
                await channel.Writer.WriteAsync(job, cancellationToken).ConfigureAwait(false);
                return;
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                await channel.Writer.WriteAsync(job, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                EdgeMetrics.RecordFailure(job.InstanceName, job.ProviderName, "queue-timeout");
                throw new TimeoutException("Timed out waiting for Edge invalidation queue space.");
            }
        }
        finally
        {
            EdgeMetrics.RecordQueueSample(channel.Reader, Stopwatch.GetElapsedTime(start));
        }
    }
}
