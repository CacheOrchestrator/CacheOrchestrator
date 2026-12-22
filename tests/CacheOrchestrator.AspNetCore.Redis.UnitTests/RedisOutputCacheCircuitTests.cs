using CacheOrchestrator.Redis;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Logging.Abstractions;

namespace CacheOrchestrator.AspNetCore.Redis.UnitTests;

public sealed class RedisOutputCacheCircuitTests
{
    private readonly IOutputCacheStore _redis = Substitute.For<IOutputCacheStore>();
    private readonly Clock _clock = new();
    private bool _connected = true;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private RedisOutputCacheCircuit Create(int seconds = 5) =>
        new(_redis, () => _connected, TimeSpan.FromSeconds(seconds), NullLogger.Instance, _clock);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Failure_skips_redis_until_one_later_request_succeeds()
    {
        RedisOutputCacheCircuit sut = Create();
        _redis.GetAsync("key", Ct).Returns(_ => ValueTask.FromException<byte[]?>(new TimeoutException()));
        Func<Task> first = async () => await sut.GetAsync("key", Ct);
        await first.Should().ThrowAsync<TimeoutException>();

        (await sut.GetAsync("key", Ct)).Should().BeNull();
        await sut.SetAsync("key", [1], null, TimeSpan.FromSeconds(1), Ct);
        await _redis.Received(1).GetAsync("key", Ct);
        await _redis.DidNotReceiveWithAnyArgs().SetAsync(default!, default!, default, default, Ct);

        _clock.Now += TimeSpan.FromSeconds(6);
        TaskCompletionSource<byte[]?> probe = new();
        _redis.GetAsync("key", Ct).Returns(_ => new ValueTask<byte[]?>(probe.Task));
        ValueTask<byte[]?> testing = sut.GetAsync("key", Ct);
        (await sut.GetAsync("key", Ct)).Should().BeNull("only one request tests Redis");
        probe.SetResult([7]);
        (await testing).Should().Equal(7);
        (await sut.GetAsync("key", Ct)).Should().Equal(7);
    }

    [Fact]
    public async Task Disconnected_redis_is_skipped_at_once_but_evictions_are_attempted()
    {
        _connected = false;
        RedisOutputCacheCircuit sut = Create();
        (await sut.GetAsync("key", Ct)).Should().BeNull();
        await _redis.DidNotReceiveWithAnyArgs().GetAsync(default!, Ct);

        _redis.EvictByTagAsync("tag", Ct).Returns(_ => ValueTask.FromException(new TimeoutException()));
        Func<Task> evict = async () => await sut.EvictByTagAsync("tag", Ct);
        await evict.Should().ThrowAsync<TimeoutException>();
        await evict.Should().ThrowAsync<TimeoutException>();
        await _redis.Received(2).EvictByTagAsync("tag", Ct);
    }

    [Fact]
    public async Task Canceled_request_does_not_count_as_a_failure()
    {
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        RedisOutputCacheCircuit sut = Create();
        _redis.GetAsync("key", canceled.Token).Returns(_ => ValueTask.FromCanceled<byte[]?>(canceled.Token));
        Func<Task> read = async () => await sut.GetAsync("key", canceled.Token);
        await read.Should().ThrowAsync<OperationCanceledException>();

        await sut.GetAsync("key", Ct);
        await _redis.Received(1).GetAsync("key", Ct);
    }
}
