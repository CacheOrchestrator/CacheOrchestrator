using CacheOrchestrator.Configuration;
using System.Collections.Concurrent;

namespace CacheOrchestrator.Admin;

/// <summary>
/// Process-local live counters for Admin API.
/// Stores raw counters only; fat v1 DTOs are projected on read.
/// </summary>
internal sealed class InMemoryAdminStatsCollector : IAdminStatsCollector
{
    private readonly ConcurrentDictionary<string, AdminCounterSet> _domains =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, AdminCounterSet> _endpoints =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, string?> _endpointConfiguredDomain =
        new(StringComparer.Ordinal);

    private readonly string _instanceId;
    private readonly TimeProvider _time;

    public InMemoryAdminStatsCollector(
        CacheOrchestratorOptions.AdminOptions adminOptions,
        string instanceId,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(adminOptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        TrackEndpoints = adminOptions.TrackEndpoints;
        TrackLatency = adminOptions.TrackLatency;
        TrackResultSize = adminOptions.TrackResultSize;
        _instanceId = instanceId.Trim();
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public bool IsEnabled => true;

    /// <inheritdoc />
    public bool TrackEndpoints { get; }

    /// <inheritdoc />
    public bool TrackLatency { get; }

    /// <inheritdoc />
    public bool TrackResultSize { get; }

    /// <inheritdoc />
    public void RecordOutput(string? endpointKey, string? domain, string result)
    {
        if (!string.IsNullOrEmpty(domain))
            ApplyOutput(GetDomain(domain), result);

        if (TrackEndpoints && !string.IsNullOrEmpty(endpointKey))
        {
            AdminCounterSet ep = GetEndpoint(endpointKey);
            ApplyOutput(ep, result);
            RememberEndpointDomain(endpointKey, domain);
        }
    }

    /// <inheritdoc />
    public void RecordDataCache(
        string? endpointKey,
        string? domain,
        string result,
        long? elapsedTicks = null,
        long? resultSizeBytes = null)
    {
        if (!string.IsNullOrEmpty(domain))
            ApplyDataCache(GetDomain(domain), result, elapsedTicks, resultSizeBytes);

        if (TrackEndpoints && !string.IsNullOrEmpty(endpointKey))
        {
            AdminCounterSet ep = GetEndpoint(endpointKey);
            ApplyDataCache(ep, result, elapsedTicks, resultSizeBytes);
            RememberEndpointDomain(endpointKey, domain);
        }
    }

    /// <inheritdoc />
    public void RecordFactory(AdminFactoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!string.IsNullOrEmpty(record.Domain))
            ApplyFactory(GetDomain(record.Domain), record.Failed, record.ElapsedTicks, record.ResultSizeBytes);

        if (TrackEndpoints && !string.IsNullOrEmpty(record.EndpointKey))
        {
            AdminCounterSet ep = GetEndpoint(record.EndpointKey);
            ApplyFactory(ep, record.Failed, record.ElapsedTicks, record.ResultSizeBytes);
            RememberEndpointDomain(record.EndpointKey, record.Domain);
        }
    }

    /// <inheritdoc />
    public void RecordInvalidation(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return;

        AdminCounterSet set = GetDomain(DomainName.Normalize(domain));
        Interlocked.Increment(ref set.Invalidations);
        Interlocked.Exchange(ref set.LastInvalidationUtcTicks, _time.GetUtcNow().UtcTicks);
    }

    /// <inheritdoc />
    public AdminLiveStatsRawSnapshot GetRawSnapshot()
    {
        List<AdminDomainCountersDto> domains = [];
        foreach ((string name, AdminCounterSet counters) in _domains)
        {
            AdminCounterSnapshot c = counters.Read();
            domains.Add(ToDomainCounters(name, _instanceId, c));
        }

        List<AdminEndpointCountersDto> endpoints = [];
        foreach ((string route, AdminCounterSet counters) in _endpoints)
        {
            _endpointConfiguredDomain.TryGetValue(route, out string? configured);
            AdminCounterSnapshot c = counters.Read();
            endpoints.Add(ToEndpointCounters(route, _instanceId, configured, c));
        }

        return new AdminLiveStatsRawSnapshot
        {
            InstanceId = _instanceId,
            CollectedAtUtc = _time.GetUtcNow(),
            Domains = [.. domains.OrderBy(d => d.Name, StringComparer.Ordinal)],
            UnassignedEndpoints = endpoints,
            Endpoints = endpoints
        };
    }

    private AdminCounterSet GetDomain(string domain) =>
        _domains.GetOrAdd(DomainName.Normalize(domain), static _ => new AdminCounterSet());

    private AdminCounterSet GetEndpoint(string endpointKey) =>
        _endpoints.GetOrAdd(endpointKey, static _ => new AdminCounterSet());

    private void RememberEndpointDomain(string endpointKey, string? domain)
    {
        if (string.IsNullOrEmpty(domain))
            return;

        string normalized = DomainName.Normalize(domain);
        _endpointConfiguredDomain.AddOrUpdate(
            endpointKey,
            normalized,
            (_, existing) => existing ?? normalized);
    }

    private static void ApplyOutput(AdminCounterSet set, string result)
    {
        switch (result)
        {
            case "hit":
                Interlocked.Increment(ref set.OutputCacheHits);
                break;
            case "miss":
                Interlocked.Increment(ref set.OutputCacheMisses);
                break;
            case "bypass":
                Interlocked.Increment(ref set.OutputCacheBypass);
                break;
            case "off":
                Interlocked.Increment(ref set.OutputCacheOff);
                break;
            default:
                break;
        }
    }

    private void ApplyDataCache(
        AdminCounterSet set,
        string result,
        long? elapsedTicks,
        long? resultSizeBytes)
    {
        switch (result)
        {
            case "hit":
                Interlocked.Increment(ref set.DataCacheHits);
                break;
            case "miss":
                Interlocked.Increment(ref set.DataCacheMisses);
                Interlocked.Increment(ref set.FactoryRuns);
                break;
            case "stale":
                Interlocked.Increment(ref set.DataCacheStale);
                Interlocked.Increment(ref set.FactoryRuns);
                Interlocked.Increment(ref set.FactoryFailures);
                break;
            case "fail":
                // Hard factory throw (no fail-safe value returned). Factory still ran.
                Interlocked.Increment(ref set.FactoryRuns);
                Interlocked.Increment(ref set.FactoryFailures);
                break;
            case "bypass":
                Interlocked.Increment(ref set.DataCacheBypass);
                Interlocked.Increment(ref set.FactoryRuns);
                break;
            case "off":
            case "unresolved":
                Interlocked.Increment(ref set.FactoryRuns);
                break;
            default:
                break;
        }

        // Factory-path duration only (miss / stale / hard fail). Hits must not dilute avg factory cost.
        if (TrackLatency
            && elapsedTicks is long ticks
            && IsFactoryPathResult(result))
        {
            Interlocked.Add(ref set.FactorySumTicks, ticks);
            Interlocked.Increment(ref set.FactoryCount);
        }

        // Successful factory materialization size only (miss with known size).
        if (TrackResultSize
            && resultSizeBytes is long size
            && size >= 0
            && result is "miss" or "off" or "unresolved" or "bypass")
        {
            Interlocked.Add(ref set.FactoryResultSizeSumBytes, size);
            Interlocked.Increment(ref set.FactoryResultSizeCount);
        }
    }

    /// <summary>Results where the value factory ran (including data cache disabled / unresolved / bypass).</summary>
    internal static bool IsFactoryPathResult(string result) =>
        result is "miss" or "stale" or "fail" or "off" or "unresolved" or "bypass";

    private void ApplyFactory(
        AdminCounterSet set,
        bool failed,
        long? elapsedTicks,
        long? resultSizeBytes)
    {
        Interlocked.Increment(ref set.FactoryRuns);
        if (failed)
            Interlocked.Increment(ref set.FactoryFailures);

        if (TrackLatency && elapsedTicks is long ticks)
        {
            Interlocked.Add(ref set.FactorySumTicks, ticks);
            Interlocked.Increment(ref set.FactoryCount);
        }

        if (TrackResultSize && resultSizeBytes is >= 0)
        {
            Interlocked.Add(ref set.FactoryResultSizeSumBytes, resultSizeBytes.Value);
            Interlocked.Increment(ref set.FactoryResultSizeCount);
        }
    }

    private static AdminDomainCountersDto ToDomainCounters(
        string name,
        string instanceId,
        in AdminCounterSnapshot c)
    {
        DateTimeOffset? lastInv = c.LastInvalidationUtcTicks > 0
            ? new DateTimeOffset(c.LastInvalidationUtcTicks, TimeSpan.Zero)
            : null;

        return new AdminDomainCountersDto
        {
            Name = name,
            InstanceId = instanceId,
            Version = string.Empty,
            LastInvalidationUtc = lastInv,
            Invalidations = c.Invalidations,
            OutputCacheHits = c.OutputCacheHits,
            OutputCacheMisses = c.OutputCacheMisses,
            OutputCacheBypass = c.OutputCacheBypass,
            OutputCacheOff = c.OutputCacheOff,
            DataCacheHits = c.DataCacheHits,
            DataCacheMisses = c.DataCacheMisses,
            DataCacheStale = c.DataCacheStale,
            DataCacheBypass = c.DataCacheBypass,
            FactoryRuns = c.FactoryRuns,
            FactoryFailures = c.FactoryFailures,
            FactoryDurationSumMs = c.FactoryDurationSumMs,
            FactoryDurationCount = c.FactoryDurationCount,
            FactoryResultSizeSumBytes = c.FactoryResultSizeSumBytes,
            FactoryResultSizeCount = c.FactoryResultSizeCount,
            Endpoints = []
        };
    }

    private static AdminEndpointCountersDto ToEndpointCounters(
        string route,
        string instanceId,
        string? configuredDomain,
        in AdminCounterSnapshot c) =>
        new()
        {
            Route = route,
            InstanceId = instanceId,
            ConfiguredDomain = configuredDomain,
            OutputCacheHits = c.OutputCacheHits,
            OutputCacheMisses = c.OutputCacheMisses,
            OutputCacheBypass = c.OutputCacheBypass,
            OutputCacheOff = c.OutputCacheOff,
            DataCacheHits = c.DataCacheHits,
            DataCacheMisses = c.DataCacheMisses,
            DataCacheStale = c.DataCacheStale,
            DataCacheBypass = c.DataCacheBypass,
            FactoryRuns = c.FactoryRuns,
            FactoryFailures = c.FactoryFailures,
            FactoryDurationSumMs = c.FactoryDurationSumMs,
            FactoryDurationCount = c.FactoryDurationCount,
            FactoryResultSizeSumBytes = c.FactoryResultSizeSumBytes,
            FactoryResultSizeCount = c.FactoryResultSizeCount
        };
}
