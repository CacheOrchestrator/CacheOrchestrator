using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.IO.Pipelines;

namespace CacheOrchestrator.Redis;

/// <summary>
/// Skips reads and writes of the Output Cache while Redis is unavailable, so requests continue without waiting for it.
/// Evictions always try Redis: skipping one would hide that an old response may still be stored.
/// </summary>
internal sealed class RedisOutputCacheCircuit(
    IOutputCacheStore inner,
    Func<bool> isConnected,
    TimeSpan breakDuration,
    ILogger logger,
    TimeProvider? timeProvider = null) : IOutputCacheBufferStore
{
    private readonly IOutputCacheBufferStore? _buffered = inner as IOutputCacheBufferStore;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private long _retryAt; // UTC ticks; 0 while closed
    private int _reported;

    public async ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) =>
        TryEnter()
            ? await RunAsync(inner.GetAsync(key, cancellationToken), cancellationToken).ConfigureAwait(false)
            : null;

    public async ValueTask<bool> TryGetAsync(string key, PipeWriter destination, CancellationToken cancellationToken)
    {
        if (!TryEnter())
            return false;
        if (_buffered is not null)
            return await RunAsync(_buffered.TryGetAsync(key, destination, cancellationToken), cancellationToken).ConfigureAwait(false);

        byte[]? value = await RunAsync(inner.GetAsync(key, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (value is null)
            return false;
        await destination.WriteAsync(value, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async ValueTask SetAsync(
        string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
    {
        if (TryEnter())
            await RunAsync(Completed(inner.SetAsync(key, value, tags, validFor, cancellationToken)), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask SetAsync(
        string key, ReadOnlySequence<byte> value, ReadOnlyMemory<string> tags, TimeSpan validFor, CancellationToken cancellationToken)
    {
        if (!TryEnter())
            return;
        ValueTask set = _buffered is not null
            ? _buffered.SetAsync(key, value, tags, validFor, cancellationToken)
            : inner.SetAsync(key, value.ToArray(), tags.ToArray(), validFor, cancellationToken);
        await RunAsync(Completed(set), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken) =>
        await RunAsync(Completed(inner.EvictByTagAsync(tag, cancellationToken)), cancellationToken).ConfigureAwait(false);

    private static async ValueTask<bool> Completed(ValueTask operation)
    {
        await operation.ConfigureAwait(false);
        return true;
    }

    private bool TryEnter()
    {
        if (!isConnected())
        {
            Report();
            return false;
        }

        long retryAt = Volatile.Read(ref _retryAt);
        if (retryAt == 0)
            return true;
        // After the pause one request tests Redis. The others keep skipping it until that request succeeds.
        long now = _time.GetUtcNow().UtcTicks;
        return now >= retryAt
            && Interlocked.CompareExchange(ref _retryAt, now + breakDuration.Ticks, retryAt) == retryAt;
    }

    private async ValueTask<TResult> RunAsync<TResult>(ValueTask<TResult> operation, CancellationToken cancellationToken)
    {
        try
        {
            TResult result = await operation.ConfigureAwait(false);
            if (Volatile.Read(ref _retryAt) != 0)
                Volatile.Write(ref _retryAt, 0);
            if (Volatile.Read(ref _reported) != 0 && Interlocked.Exchange(ref _reported, 0) != 0)
                logger.LogInformation("Redis Output Cache is available again.");
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (breakDuration > TimeSpan.Zero)
                Volatile.Write(ref _retryAt, _time.GetUtcNow().UtcTicks + breakDuration.Ticks);
            Report();
            throw;
        }
    }

    private void Report()
    {
        if (Volatile.Read(ref _reported) == 0 && Interlocked.Exchange(ref _reported, 1) == 0)
            logger.LogWarning("Redis Output Cache is unavailable. Responses are generated without it until Redis returns.");
    }
}
