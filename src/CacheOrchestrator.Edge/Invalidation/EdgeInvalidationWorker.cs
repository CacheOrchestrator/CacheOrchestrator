using CacheOrchestrator.Edge.Configuration;
using CacheOrchestrator.Edge.Diagnostics;
using CacheOrchestrator.Edge.Providers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Threading.Channels;

namespace CacheOrchestrator.Edge.Invalidation;

internal sealed class EdgeInvalidationWorker : BackgroundService
{
    private readonly EdgeInvalidationChannel _channel;
    private readonly EdgeProviderCatalog _providers;
    private readonly IOptionsMonitor<CacheOrchestratorEdgeOptions> _options;
    private readonly ILogger<EdgeInvalidationWorker> _logger;
    private readonly CancellationTokenSource _abort = new();
    private readonly CancellationToken _abortToken;
    private int _disposed;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal EdgeWorkerMetrics Metrics { get; }

    public EdgeInvalidationWorker(
        EdgeInvalidationChannel channel,
        EdgeProviderCatalog providers,
        IOptionsMonitor<CacheOrchestratorEdgeOptions> options,
        ILogger<EdgeInvalidationWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _channel = channel;
        Metrics = new(channel.Channel.Reader);
        _providers = providers;
        _options = options;
        _logger = logger;
        _abortToken = _abort.Token;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
        // .NET 10 schedules ExecuteAsync on the pool. Ensure it has started before StopAsync
        // can cancel that scheduled delegate and strand jobs admitted during startup.
        Task completed = await Task.WhenAny(_started.Task, ExecuteTask!).WaitAsync(cancellationToken).ConfigureAwait(false);
        await completed.ConfigureAwait(false);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _channel.Channel.Writer.TryComplete();
        using CancellationTokenRegistration deadline = cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), _abort);
        try
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The host's wait callback can finish StopAsync before our cancellation callback
            // runs. Propagate the deadline before disposing that registration in either order.
            if (cancellationToken.IsCancellationRequested)
                _abort.Cancel();
        }
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _abort.Cancel();
        base.Dispose();
        Metrics.Dispose();
        _abort.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _started.TrySetResult();
        ChannelReader<EdgeInvalidationJob> reader = _channel.Channel.Reader;
        var groups = new Dictionary<EdgeInvalidationTarget, PendingGroup>();
        var active = new Dictionary<EdgeInvalidationTarget, Delivery>();
        Task<bool>? readable = null;
        bool closed = false;
        int pendingJobs = 0;
        try
        {
            while (!closed || active.Count != 0 || groups.Count != 0)
            {
                _abortToken.ThrowIfCancellationRequested();
                foreach ((EdgeInvalidationTarget target, Delivery delivery) in active.ToArray())
                {
                    if (!delivery.Work.IsCompleted)
                        continue;
                    await delivery.Work.ConfigureAwait(false);
                    active.Remove(target);
                }

                EdgeQueueOptions options = _options.CurrentValue.EdgeQueue;
                long oldestPending = long.MaxValue;
                foreach ((EdgeInvalidationTarget target, PendingGroup group) in groups.ToArray())
                {
                    if (active.Count >= options.MaxParallelism || active.ContainsKey(target))
                    {
                        oldestPending = Math.Min(oldestPending, group.Oldest);
                        continue;
                    }
                    active.Add(target, new Delivery(group.Tags, DeliverAsync(target, group.Tags, _abortToken)));
                    pendingJobs -= group.Jobs;
                    groups.Remove(target);
                }
                Metrics.SetPending(pendingJobs, groups.Count, oldestPending);

                // Bound the look-ahead even when all queued jobs belong to a retrying target.
                if (!closed && active.Count < options.MaxParallelism && pendingJobs < _channel.Capacity)
                    readable ??= reader.WaitToReadAsync(_abortToken).AsTask();

                if (active.Count > 0)
                {
                    IEnumerable<Task> waits = active.Values.Select(item => item.Work);
                    await Task.WhenAny(readable is null ? waits : waits.Append(readable)).ConfigureAwait(false);
                    if (readable is not { IsCompleted: true })
                        continue;
                }

                if (readable is null)
                    continue;
                closed = !await readable.ConfigureAwait(false);
                readable = null;
                if (closed || !reader.TryRead(out EdgeInvalidationJob? first))
                    continue;

                Add(first, groups);
                pendingJobs++;
                Metrics.SetPending(pendingJobs, groups.Count, Math.Min(oldestPending, first.CreatedAt));
                if (options.FlushIntervalSeconds > 0 && !stoppingToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(options.FlushIntervalSeconds), stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        // Closing the writer interrupts coalescing but allows delivery until the deadline.
                    }
                }
                int count = Math.Min(reader.Count, _channel.Capacity - pendingJobs);
                for (int i = 0; i < count && reader.TryRead(out EdgeInvalidationJob? job); i++)
                {
                    Add(job, groups);
                    pendingJobs++;
                }
            }
        }
        catch (OperationCanceledException) when (_abortToken.IsCancellationRequested)
        {
            await Task.WhenAll(active.Values.Select(item => item.Work))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            foreach ((EdgeInvalidationTarget target, Delivery delivery) in active)
            {
                GetGroup(groups, target).Tags.UnionWith(delivery.Tags);
            }
            while (reader.TryRead(out EdgeInvalidationJob? job))
                Add(job, groups);
            foreach ((EdgeInvalidationTarget target, PendingGroup group) in groups)
            {
                HashSet<string> tags = group.Tags;
                if (tags.Count == 0)
                    continue;
                EdgeMetrics.RecordFailure(target.InstanceName, target.ProviderName, "shutdown-deadline");
                _logger.LogWarning(
                    "Edge shutdown deadline left {TagCount} undelivered tags for instance '{Instance}' provider={Provider}.",
                    tags.Count, target.InstanceName, target.ProviderName);
            }
        }
        finally
        {
            Metrics.SetPending(0, 0, long.MaxValue);
        }
    }

    private sealed record Delivery(HashSet<string> Tags, Task Work);

    private async Task DeliverAsync(EdgeInvalidationTarget target, HashSet<string> tags, CancellationToken cancellationToken)
    {
        Metrics.StartDelivery();
        try
        {
            IEdgeInvalidationProvider provider = _providers.ResolveInvalidation(target.ProviderName);
            foreach (string[] batch in tags.ToArray().Chunk(provider.Capabilities.MaxInvalidationBatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await InvalidateBatchAsync(provider, target, batch, cancellationToken).ConfigureAwait(false);
                tags.ExceptWith(batch);
            }
        }
        finally
        {
            Metrics.EndDelivery();
        }
    }

    private sealed class PendingGroup
    {
        public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);
        public int Jobs { get; set; }
        public long Oldest { get; set; } = long.MaxValue;
    }

    private static PendingGroup GetGroup(Dictionary<EdgeInvalidationTarget, PendingGroup> groups, EdgeInvalidationTarget target)
    {
        if (!groups.TryGetValue(target, out PendingGroup? group))
        {
            group = new();
            groups.Add(target, group);
        }
        return group;
    }

    private static void Add(EdgeInvalidationJob job, Dictionary<EdgeInvalidationTarget, PendingGroup> groups)
    {
        PendingGroup group = GetGroup(groups, job.Target);
        group.Jobs++;
        group.Oldest = Math.Min(group.Oldest, job.CreatedAt);
        group.Tags.UnionWith(job.Tags);
    }

    private async Task InvalidateBatchAsync(
        IEdgeInvalidationProvider provider,
        EdgeInvalidationTarget target,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken)
    {
        string instanceName = target.InstanceName;
        EdgeQueueOptions queueOptions = _options.CurrentValue.EdgeQueue;
        for (int attempt = 1; attempt <= queueOptions.MaxAttempts; attempt++)
        {
            EdgeInvalidationResult result;
            try
            {
                result = await provider.InvalidateAsync(
                    new EdgeInvalidationRequest { Target = target, Tags = tags },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                result = new EdgeInvalidationResult
                {
                    IsTransient = true,
                    Error = ex.GetType().Name
                };
            }

            if (result.Succeeded)
            {
                EdgeMetrics.RecordPurged(instanceName, provider.Name, tags.Count);
                _logger.LogDebug(
                    "Edge invalidation succeeded for instance '{Instance}' provider={Provider} tags={TagCount}",
                    instanceName,
                    provider.Name,
                    tags.Count);
                return;
            }

            if (!result.IsTransient || attempt == queueOptions.MaxAttempts)
            {
                EdgeMetrics.RecordFailure(instanceName, provider.Name, result.IsTransient ? "exhausted" : "permanent");
                _logger.LogWarning(
                    "Edge invalidation failed for instance '{Instance}' provider={Provider} tags={TagCount} attempt={Attempt}: {Error}",
                    instanceName,
                    provider.Name,
                    tags.Count,
                    attempt,
                    result.Error ?? "provider rejected request");
                return;
            }

            TimeSpan delay = result.RetryAfter ?? TimeSpan.FromSeconds(Math.Min(
                86400d, queueOptions.RetryBaseDelaySeconds * Math.Pow(2, Math.Min(attempt - 1, 31))));
            // Split long provider delays without overflowing a timer or shortening Retry-After.
            while (delay > TimeSpan.FromDays(1))
            {
                await Task.Delay(TimeSpan.FromDays(1), cancellationToken).ConfigureAwait(false);
                delay -= TimeSpan.FromDays(1);
            }
            if (delay < TimeSpan.Zero)
                delay = TimeSpan.Zero;
            await Task.Delay(delay + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 251)), cancellationToken).ConfigureAwait(false);
        }
    }
}
