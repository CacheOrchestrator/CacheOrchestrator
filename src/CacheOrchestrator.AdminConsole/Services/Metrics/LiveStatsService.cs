using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Services.Hints;

namespace CacheOrchestrator.AdminConsole.Services.Metrics;

/// <summary>
/// Builds the Live page snapshot: fixed short-lookback Prometheus rates + instance health.
/// Independent of the global Range picker.
/// </summary>
public sealed class LiveStatsService
{
    /// <summary>Fixed rate window for live rates (not the Console Range).</summary>
    public const string DefaultLookback = "1m";

    private readonly IMetricsQueryClient _client;
    private readonly MetricsQueryService _metrics;
    private readonly AdminFanOutService _fanOut;
    private readonly HintEngine _hints;
    private readonly TimeProvider _time;

    public LiveStatsService(
        IMetricsQueryClient client,
        MetricsQueryService metrics,
        AdminFanOutService fanOut,
        HintEngine hints,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(fanOut);
        ArgumentNullException.ThrowIfNull(hints);
        ArgumentNullException.ThrowIfNull(time);
        _client = client;
        _metrics = metrics;
        _fanOut = fanOut;
        _hints = hints;
        _time = time;
    }

    public async Task<LiveSnapshotDto> GetAsync(CancellationToken cancellationToken = default)
    {
        DateTimeOffset now = _time.GetUtcNow();
        string lookback = DefaultLookback;

        Task<IReadOnlyList<InstanceStatusDto>> instancesTask =
            _fanOut.GetInstancesAsync(cancellationToken);
        Task<MetricsStatusDto> metricsTask =
            _metrics.GetStatusAsync(probe: true, cancellationToken);
        Task<FanOutResultDto<IReadOnlyList<AdminDomainConfigDto>>> cfgTask =
            _fanOut.GetDomainsAsync(cancellationToken);

        // Hints: evaluate HintEngine on synthetic stats from live rates (no WindowStats nest).

        IReadOnlyList<InstanceStatusDto> instances = await instancesTask.ConfigureAwait(false);
        MetricsStatusDto metricsStatus = await metricsTask.ConfigureAwait(false);

        int healthy = instances.Count(i => i.Status == InstanceHealthStatus.Healthy);
        int degraded = instances.Count(i => i.Status == InstanceHealthStatus.Degraded);
        int down = instances.Count(i => i.Status == InstanceHealthStatus.Down);

        if (metricsStatus.Status != MetricsStoreStatusCodes.Connected)
        {
            return Empty(
                metricsStatus.Status,
                lookback,
                now,
                metricsStatus,
                instances,
                healthy,
                degraded,
                down,
                metricsStatus.Error);
        }

        try
        {
            string oc = MetricsPanelCatalog.OcRequests;
            var responses = Q($"sum by (domain,route,result,served_by) (rate({oc}[{lookback}]))", now, cancellationToken);
            var reads = Q($"sum by (domain,route,result) (rate({MetricsPanelCatalog.DcRequests}[{lookback}]))", now, cancellationToken);
            var runs = Q($"sum by (domain,route,result) (rate({MetricsPanelCatalog.FactoryRuns}[{lookback}]))", now, cancellationToken);
            var clusterInv = Q($"sum(rate({MetricsPanelCatalog.Invalidations}[{lookback}]))", now, cancellationToken);
            var instOc = Q($"sum by (instance_id) (rate({oc}[{lookback}]))", now, cancellationToken);
            await Task.WhenAll(responses, reads, runs, clusterInv, instOc, cfgTask).ConfigureAwait(false);

            Dictionary<string, RateBucket> domains = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, RateBucket> endpoints = new(StringComparer.Ordinal);
            Dictionary<string, string?> epDomain = new(StringComparer.Ordinal);
            RateBucket total = new();
            void Accumulate(IReadOnlyList<PrometheusInstantSample> samples, string layer)
            {
                foreach (var sample in samples)
                {
                    if (sample.Value is not double rate || !double.IsFinite(rate) || rate < 0)
                        continue;
                    string domain = PrometheusSampleHelpers.Label(sample.Metric, "domain");
                    string route = PrometheusSampleHelpers.Label(sample.Metric, "route");
                    string result = PrometheusSampleHelpers.Label(sample.Metric, "result");
                    string source = PrometheusSampleHelpers.Label(sample.Metric, "served_by");
                    total.Record(layer, rate, result, source);
                    if (domain.Length > 0)
                        Get(domains, domain).Record(layer, rate, result, source);
                    if (route.Length > 0)
                    {
                        Get(endpoints, route).Record(layer, rate, result, source);
                        if (layer == "oc")
                            PrometheusSampleHelpers.RecordRouteOwner(epDomain, route, domain, rate);
                    }
                }
            }

            Accumulate(await responses.ConfigureAwait(false), "oc");
            Accumulate(await reads.ConfigureAwait(false), "dc");
            Accumulate(await runs.ConfigureAwait(false), "factory");
            var layers = total.Counts.BuildLayers();
            double? invRate = FirstValue(await clusterInv.ConfigureAwait(false));

            LiveClusterDto cluster = new()
            {
                HealthyCount = healthy,
                DegradedCount = degraded,
                DownCount = down,
                InstanceCount = instances.Count,
                RequestRate = total.Rps,
                FactoryRate = total.FactoryRate,
                InvalidationRate = invRate,
                OutputCacheHitShare = layers.Pipeline.OutputCacheHitShare,
                DataCacheHitShare = layers.Pipeline.DataCacheHitShare,
                FactoryShare = layers.Pipeline.FactoryShare,
                FactoryFailShare = total.Counts.Responses > 0
                    ? total.Counts.FailedRequests / total.Counts.Responses : null,
            };

            Dictionary<string, double> instRps = ToMap(await instOc.ConfigureAwait(false), "instance_id");
            var labels = AssignLabels(instances, instRps);
            var unassigned = instRps.Keys.ToHashSet(StringComparer.Ordinal);
            foreach (string? id in labels.Values)
            {
                if (id is not null)
                    unassigned.Remove(id);
            }
            var liveInstances = instances.Select(i =>
            {
                bool observed = labels.TryGetValue(i, out string? label);
                long? requests = label is null ? null : LiveHintProjector.EstimateRequests(instRps[label]);
                return new InstanceStatusDto
                {
                    Id = i.Id,
                    Url = i.Url,
                    Status = i.Status,
                    ReportedInstanceId = i.ReportedInstanceId,
                    EmitDiagnosticsHeaders = i.EmitDiagnosticsHeaders,
                    LatencyMs = i.LatencyMs,
                    StartedAtUtc = i.StartedAtUtc,
                    UptimeSeconds = i.UptimeSeconds,
                    Error = i.Error,
                    Requests = requests,
                    MetricsAmbiguous = (observed && label is null) || unassigned.Contains(i.Id)
                        || (i.ReportedInstanceId is not null && unassigned.Contains(i.ReportedInstanceId)),
                    HintSummary = i.HintSummary,
                };
            }).ToList();

            var domainRates = domains
                .Where(kv => !string.IsNullOrEmpty(kv.Key) && kv.Key is not "_" && !kv.Key.Contains('/', StringComparison.Ordinal))
                .Select(kv => ToEntity(kv.Key, domain: null, kv.Value))
                .Where(e => e.RequestRate > 0)
                .OrderByDescending(e => e.RequestRate)
                .ThenBy(e => e.Name, StringComparer.Ordinal)
                .ToList();

            // All live endpoints (client applies search/sort); no artificial top-N cut.
            var endpointRates = endpoints
                .Select(kv => ToEntity(kv.Key, epDomain.GetValueOrDefault(kv.Key), kv.Value))
                .Where(e => e.RequestRate > 0)
                .OrderByDescending(e => e.RequestRate)
                .ThenBy(e => e.Name, StringComparer.Ordinal)
                .ToList();

            HashSet<string> hotDomains = new(domainRates.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
            List<string> quietNames = [];
            FanOutResultDto<IReadOnlyList<AdminDomainConfigDto>> cfg =
                await cfgTask.ConfigureAwait(false);
            foreach (AdminDomainConfigDto c in cfg.Data ?? [])
            {
                if (!hotDomains.Contains(c.Name))
                    quietNames.Add(c.Name);
            }

            quietNames.Sort(StringComparer.OrdinalIgnoreCase);

            Dictionary<string, AdminDomainConfigDto> configByName = new(StringComparer.OrdinalIgnoreCase);
            foreach (AdminDomainConfigDto c in cfg.Data ?? [])
                configByName.TryAdd(c.Name, c);

            AdminHintSummaryDto hintSummary = LiveHintProjector.Evaluate(
                _hints, domainRates, endpointRates, quietNames, configByName);

            var domainRows = domainRates.Select(e =>
            {
                configByName.TryGetValue(e.Name, out AdminDomainConfigDto? cfgDto);
                return _hints.WithHints(LiveHintProjector.ToDomainStats(e, cfgDto), cfgDto);
            }).ToList();

            var endpointRows = endpointRates
                .Select(e => _hints.WithHints(LiveHintProjector.ToEndpointStats(e)))
                .ToList();

            List<AdminDomainStatsDto> quietRows = [];
            foreach (string name in quietNames)
            {
                if (!configByName.TryGetValue(name, out AdminDomainConfigDto? cfgDto))
                    continue;
                quietRows.Add(_hints.WithHints(LiveHintProjector.ToQuietDomainStats(cfgDto), cfgDto));
            }

            return new LiveSnapshotDto
            {
                Status = MetricsStoreStatusCodes.Connected,
                Lookback = lookback,
                QueriedAtUtc = now,
                Metrics = metricsStatus,
                Cluster = cluster,
                Pipeline = layers.Pipeline,
                Instances = liveInstances,
                Domains = domainRows,
                Endpoints = endpointRows,
                QuietDomains = quietRows,
                HintSummary = hintSummary,
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException or TimeoutException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Empty(
                MetricsStoreStatusCodes.Disconnected,
                lookback,
                now,
                metricsStatus,
                instances,
                healthy,
                degraded,
                down,
                ex.Message);
        }
    }

    private async Task<IReadOnlyList<PrometheusInstantSample>> Q(
        string promQl,
        DateTimeOffset at,
        CancellationToken cancellationToken) =>
        await _client.QueryInstantAsync(promQl, at, cancellationToken).ConfigureAwait(false);

    private static LiveSnapshotDto Empty(
        string status,
        string lookback,
        DateTimeOffset now,
        MetricsStatusDto? metrics,
        IReadOnlyList<InstanceStatusDto> instances,
        int healthy,
        int degraded,
        int down,
        string? error) =>
        new()
        {
            Status = status,
            Lookback = lookback,
            QueriedAtUtc = now,
            Error = error,
            Metrics = metrics,
            Cluster = new LiveClusterDto
            {
                HealthyCount = healthy,
                DegradedCount = degraded,
                DownCount = down,
                InstanceCount = instances.Count,
            },
            Instances = instances.ToArray(),
            Domains = [],
            Endpoints = [],
            QuietDomains = [],
            HintSummary = new AdminHintSummaryDto(),
        };

    private static LiveEntityRateDto ToEntity(string name, string? domain, RateBucket b) =>
        new()
        {
            Name = name,
            Domain = domain,
            RequestRate = b.Rps ?? 0,
            Counts = b.Counts
        };

    private static double? FirstValue(IReadOnlyList<PrometheusInstantSample> samples) =>
        PrometheusSampleHelpers.FirstValue(samples);

    // Match the window view. An exclusive scrape label resolves its owner first,
    // leaving fewer candidates for overlapping configured and reported IDs.
    private static Dictionary<InstanceStatusDto, string?> AssignLabels(
        IReadOnlyList<InstanceStatusDto> instances, Dictionary<string, double> rates)
    {
        Dictionary<string, HashSet<InstanceStatusDto>> owners = new(StringComparer.Ordinal);
        foreach (InstanceStatusDto instance in instances)
        {
            foreach (string? id in new[] { instance.Id, instance.ReportedInstanceId })
            {
                if (id is null || !rates.ContainsKey(id))
                    continue;
                if (!owners.TryGetValue(id, out var candidates))
                    owners[id] = candidates = [];
                candidates.Add(instance);
            }
        }

        Dictionary<InstanceStatusDto, string?> assigned = [];
        while (owners.Count > 0)
        {
            var exclusive = owners.Where(pair => pair.Value.Count == 1)
                .GroupBy(pair => pair.Value.Single(), pair => pair.Key).ToArray();
            if (exclusive.Length == 0)
                break;

            foreach (var group in exclusive)
                assigned[group.Key] = group.Count() == 1 ? group.Single() : null;
            foreach ((string id, var candidates) in owners)
            {
                candidates.RemoveWhere(assigned.ContainsKey);
                if (candidates.Count == 0)
                    owners.Remove(id);
            }
        }
        foreach (var candidate in owners.Values.SelectMany(set => set))
            assigned[candidate] = null;
        return assigned;
    }

    private static Dictionary<string, double> ToMap(
        IReadOnlyList<PrometheusInstantSample> samples,
        string label)
    {
        Dictionary<string, double> map = new(StringComparer.Ordinal);
        foreach (PrometheusInstantSample s in samples)
        {
            string key = PrometheusSampleHelpers.Label(s.Metric, label);
            if (key.Length == 0 || s.Value is not double v || v < 0 || !double.IsFinite(v))
                continue;
            map[key] = map.GetValueOrDefault(key) + v;
        }

        return map;
    }

    private static RateBucket Get(Dictionary<string, RateBucket> map, string key)
    {
        if (!map.TryGetValue(key, out RateBucket? b))
        {
            b = new RateBucket();
            map[key] = b;
        }

        return b;
    }

    private sealed class RateBucket
    {
        public double? Rps;
        public double? FactoryRate;
        public LayerBucket Counts { get; } = new();

        public void Record(string layer, double rate, string result, string source)
        {
            double count = rate * LiveHintProjector.LookbackSeconds;
            if (layer == "factory")
            {
                FactoryRate = (FactoryRate ?? 0) + rate;
                Counts.FactoryRuns += count;
                if (result is "stale" or "fail")
                    Counts.FactoryFailures += count;
                return;
            }
            if (layer == "oc")
                Rps = (Rps ?? 0) + rate;
            Counts.RecordResult(layer == "oc", result, source, count);
        }
    }
}
