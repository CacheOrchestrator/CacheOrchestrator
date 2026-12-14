using CacheOrchestrator.Edge.Configuration;
using CacheOrchestrator.Edge.Invalidation;
using CacheOrchestrator.Edge.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace CacheOrchestrator.Edge.UnitTests;

public class EdgeInvalidationWorkerTests
{
    [Fact]
    public async Task Worker_CoalescesDeduplicatesAndSplitsProviderBatches()
    {
        var provider = new RecordingProvider(maxBatchSize: 2);
        (EdgeInvalidationWorker sut, EdgeInvalidationChannel channel) = CreateWorker(provider, flushIntervalSeconds: 1);

        await sut.StartAsync(TestContext.Current.CancellationToken);
        await channel.Channel.Writer.WriteAsync(
            new EdgeInvalidationJob(new EdgeInvalidationTarget("edge", provider.Name, "edge", new Dictionary<string, string>()), ["a", "b"]),
            TestContext.Current.CancellationToken);
        await channel.Channel.Writer.WriteAsync(
            new EdgeInvalidationJob(new EdgeInvalidationTarget("edge", provider.Name, "edge", new Dictionary<string, string>()), ["b", "c"]),
            TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => provider.Requests.Count == 2);
        await sut.StopAsync(TestContext.Current.CancellationToken);

        provider.Requests.SelectMany(request => request.Tags).Should()
            .BeEquivalentTo(["a", "b", "c"]);
        provider.Requests.Should().OnlyContain(request => request.Tags.Count <= 2);
    }

    [Fact]
    public async Task Worker_RetriesTransientProviderFailure()
    {
        var provider = new RecordingProvider(
            maxBatchSize: 100,
            results:
            [
                new EdgeInvalidationResult { IsTransient = true, RetryAfter = TimeSpan.Zero },
                EdgeInvalidationResult.Success
            ]);
        (EdgeInvalidationWorker sut, EdgeInvalidationChannel channel) = CreateWorker(provider, flushIntervalSeconds: 0);

        await sut.StartAsync(TestContext.Current.CancellationToken);
        await channel.Channel.Writer.WriteAsync(
            new EdgeInvalidationJob(new EdgeInvalidationTarget("edge", provider.Name, "edge", new Dictionary<string, string>()), ["a"]),
            TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => provider.Requests.Count == 2);
        await sut.StopAsync(TestContext.Current.CancellationToken);

        provider.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Long_retry_does_not_block_another_target_in_a_later_flush()
    {
        var provider = new RecordingProvider(1, [new EdgeInvalidationResult { IsTransient = true, RetryAfter = TimeSpan.MaxValue }]);
        var (worker, channel) = CreateWorker(provider, 0, capacity: 1, parallelism: 2);
        using var lifetime = worker;
        var token = TestContext.Current.CancellationToken;
        await worker.StartAsync(token);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(
            new EdgeInvalidationTarget("a", provider.Name, "a", new Dictionary<string, string>()), ["first"]), token);
        await WaitUntilAsync(() => provider.Requests.Count == 1);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(
            new EdgeInvalidationTarget("b", provider.Name, "b", new Dictionary<string, string>()), ["second"]), token);
        await WaitUntilAsync(() => provider.Requests.Count == 2);
        provider.Requests.Last().Tags.Should().Equal("second");
        await worker.StopAsync(new CancellationToken(canceled: true));
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    [Fact]
    public async Task Live_metrics_distinguish_buffered_jobs_pending_groups_and_active_targets()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingProvider(1, firstGate: release.Task);
        var (worker, channel) = CreateWorker(provider, 0, capacity: 2, parallelism: 2);
        using var lifetime = worker;
        var token = TestContext.Current.CancellationToken;
        var a = new EdgeInvalidationTarget("a", provider.Name, "a", new Dictionary<string, string>());
        var b = new EdgeInvalidationTarget("b", provider.Name, "b", new Dictionary<string, string>());
        await worker.StartAsync(token);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(a, ["first"]), token);
        await WaitUntilAsync(() => provider.Requests.Count == 1);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(a, ["repeat"]), token);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(a, ["repeat"]), token);
        await WaitUntilAsync(() => channel.Channel.Reader.Count == 0);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(b, ["later"]), token);

        // A listener attaching after the stall must see existing work, even without another enqueue.
        using var listener = new MeterListener();
        var samples = new Dictionary<string, double>(StringComparer.Ordinal);
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter == worker.Metrics.Meter)
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) => samples[instrument.Name] = value);
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => samples[instrument.Name] = value);
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => samples[instrument.Name] = value);
        listener.Start();
        const string prefix = "cache_orchestrator.edge.";
        await WaitUntilAsync(() =>
        {
            listener.RecordObservableInstruments();
            return samples.GetValueOrDefault(prefix + "worker.pending.jobs") == 2;
        });
        samples[prefix + "worker.pending.targets"].Should().Be(1);
        samples[prefix + "worker.active.targets"].Should().Be(1);
        samples[prefix + "queue.pending"].Should().Be(3);
        samples[prefix + "queue.pending.oldest"].Should().BePositive();

        release.SetResult();
        await worker.StopAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        samples.Clear();
        listener.RecordObservableInstruments();
        samples.Should().HaveCount(5);
        samples.Values.Should().OnlyContain(value => value == 0);
        provider.Requests.SelectMany(request => request.Tags).Should().BeEquivalentTo(["first", "repeat", "later"]);
    }

    [Fact]
    public async Task Dispatch_releases_only_its_own_slots_while_another_target_is_blocked()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingProvider(1, firstGate: release.Task);
        var (worker, channel) = CreateWorker(provider, 0, capacity: 2, parallelism: 2);
        using var lifetime = worker;
        var token = TestContext.Current.CancellationToken;
        var a = new EdgeInvalidationTarget("a", provider.Name, "a", new Dictionary<string, string>());
        var b = new EdgeInvalidationTarget("b", provider.Name, "b", new Dictionary<string, string>());
        await worker.StartAsync(token);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(a, ["a1"]), token);
        await WaitUntilAsync(() => provider.Requests.Count == 1);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(a, ["a2"]), token);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(b, ["b1"]), token);
        await WaitUntilAsync(() => provider.Requests.Count == 2);
        await channel.Channel.Writer.WriteAsync(new EdgeInvalidationJob(b, ["b2"]), token);
        await WaitUntilAsync(() => provider.Requests.Count == 3);
        release.SetResult();
        await worker.StopAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        provider.Requests.SelectMany(request => request.Tags).Should().Equal("a1", "b1", "b2", "a2");
    }

    [Fact]
    public async Task Queue_timeout_does_not_replace_the_pending_job()
    {
        var channel = new EdgeInvalidationChannel(1);
        var options = Substitute.For<IOptionsMonitor<CacheOrchestratorEdgeOptions>>();
        options.CurrentValue.Returns(new CacheOrchestratorEdgeOptions { EdgeQueue = new() { EnqueueTimeoutSeconds = 1 } });
        var queue = new ChannelEdgeInvalidationQueue(channel, options);
        var target = new EdgeInvalidationTarget("a", "provider", "a", new Dictionary<string, string>());
        var token = TestContext.Current.CancellationToken;
        await queue.EnqueueAsync(new EdgeInvalidationJob(target, ["one"]), token);
        Func<Task> enqueue = () => queue.EnqueueAsync(new EdgeInvalidationJob(target, ["two"]), token).AsTask();
        await enqueue.Should().ThrowAsync<TimeoutException>();
        (await channel.Channel.Reader.ReadAsync(token)).Tags.Should().Equal("one");
        channel.Channel.Reader.Count.Should().Be(0);
    }

    private static (EdgeInvalidationWorker Worker, EdgeInvalidationChannel Channel) CreateWorker(
        RecordingProvider provider,
        int flushIntervalSeconds, int capacity = 16, int parallelism = 1)
    {
        var channel = new EdgeInvalidationChannel(capacity);
        IOptionsMonitor<CacheOrchestratorEdgeOptions> options =
            Substitute.For<IOptionsMonitor<CacheOrchestratorEdgeOptions>>();
        options.CurrentValue.Returns(new CacheOrchestratorEdgeOptions
        {
            EdgeQueue = new EdgeQueueOptions
            {
                MaxParallelism = parallelism,
                Capacity = capacity,
                FlushIntervalSeconds = flushIntervalSeconds,
                MaxAttempts = 3,
                RetryBaseDelaySeconds = 0
            }
        });
        var worker = new EdgeInvalidationWorker(
            channel,
            new EdgeProviderCatalog([], [provider]),
            options,
            NullLogger<EdgeInvalidationWorker>.Instance);
        return (worker, channel);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);

        condition().Should().BeTrue("the background purge worker should complete within the test timeout");
    }

    private sealed class RecordingProvider(
        int maxBatchSize,
        IReadOnlyList<EdgeInvalidationResult>? results = null, Task? firstGate = null) : IEdgeInvalidationProvider
    {
        private int _resultIndex;

        public string Name => "Test";

        public EdgeProviderCapabilities Capabilities { get; } = new()
        {
            SupportsTagInvalidation = true,
            MaxResponseTagBytes = 16 * 1024,
            MaxInvalidationBatchSize = maxBatchSize
        };

        public ConcurrentQueue<EdgeInvalidationRequest> Requests { get; } = new();

        public EdgeInvalidationTarget CaptureTarget(string instanceName, IConfigurationSection instanceConfiguration) =>
            new(instanceName, Name, instanceName, new Dictionary<string, string>());

        public async ValueTask<EdgeInvalidationResult> InvalidateAsync(
            EdgeInvalidationRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(request);

            int index = Interlocked.Increment(ref _resultIndex) - 1;
            if (index == 0 && firstGate is not null)
                await firstGate.WaitAsync(cancellationToken);
            EdgeInvalidationResult result = results is not null && index < results.Count
                ? results[index]
                : EdgeInvalidationResult.Success;
            return result;
        }
    }
}
