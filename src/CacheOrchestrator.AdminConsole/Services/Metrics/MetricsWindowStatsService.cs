using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Services.Hints;

namespace CacheOrchestrator.AdminConsole.Services.Metrics;

/// <summary>
/// Builds domain/endpoint stats from Prometheus for a selected time window
/// so the Console can show windowed traffic without Admin API process totals.
/// </summary>
public sealed class MetricsWindowStatsService
{
    private readonly IMetricsQueryClient _client;
    private readonly MetricsQueryService _status;
    private readonly HintEngine _hints;
    private readonly AdminFanOutService _fanOut;
    private readonly TimeProvider _time;

    public MetricsWindowStatsService(
        IMetricsQueryClient client,
        MetricsQueryService status,
        HintEngine hints,
        AdminFanOutService fanOut,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(hints);
        ArgumentNullException.ThrowIfNull(fanOut);
        ArgumentNullException.ThrowIfNull(time);
        _client = client;
        _status = status;
        _hints = hints;
        _fanOut = fanOut;
        _time = time;
    }

    // Shorter than the 5 s page refresh: each tab still gets fresh samples, tabs that refresh together share one load.
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(3);
    private CachedStats? _last;

    private sealed record CachedStats(string Key, DateTimeOffset At, WindowStatsDto Stats);

    /// <summary>
    /// Loads window aggregates. Never throws for “not configured”; returns status envelope.
    /// The last connected result is reused for the same request for three seconds.
    /// </summary>
    public async Task<WindowStatsDto> GetAsync(
        string? range,
        string? from,
        string? to,
        string? domainsCsv = null,
        CancellationToken cancellationToken = default)
    {
        string key = string.Join('\n', range, from, to, domainsCsv);
        CachedStats? last = _last;
        if (last is not null && last.Key == key && _time.GetUtcNow() - last.At < CacheFor)
            return last.Stats;

        WindowStatsDto stats = await LoadAsync(range, from, to, domainsCsv, cancellationToken).ConfigureAwait(false);
        if (stats.Status == MetricsStoreStatusCodes.Connected)
            _last = new(key, _time.GetUtcNow(), stats);
        return stats;
    }

    private async Task<WindowStatsDto> LoadAsync(
        string? range,
        string? from,
        string? to,
        string? domainsCsv,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = _time.GetUtcNow();
        var window = MetricsWindow.Resolve(range, from, to, now);
        string statsWindow = window.IsAbsolute
            ? $"Metrics store · {window.Start:u} → {window.End:u}"
            : $"Metrics store · last {window.RangeLabel}";

        MetricsStatusDto probe = await _status.GetStatusAsync(probe: true, cancellationToken).ConfigureAwait(false);
        if (probe.Status != MetricsStoreStatusCodes.Connected)
        {
            return Empty(probe.Status, window, now, statsWindow, probe.Error);
        }

        try
        {
            string rw = window.PromRangeDuration;
            IReadOnlyList<string> domainFilter = PrometheusSampleHelpers.ParseCsv(domainsCsv);

            // Window counts: last_over_time − offset (see WindowCountBy). Do not use bare increase():
            // it under-counts the first sample and can yield 0 that blocks PromQL `or`, so a brand-new
            // series appears on the first refresh then vanishes on the second.
            //
            // Domain OC/FC/inv are rolled up from per-instance series (saves 3 Prom round-trips).
            Task<IReadOnlyList<PrometheusInstantSample>> facSumTask = QueryAsync(
                WindowCountBy("domain", MetricsPanelCatalog.FactoryDurationSum, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facCntTask = QueryAsync(
                WindowCountBy("domain", MetricsPanelCatalog.FactoryDurationCount, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> ocRouteTask = QueryAsync(
                WindowCountBy("route,result,domain,served_by", MetricsPanelCatalog.OcRequests, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> fcRouteTask = QueryAsync(
                WindowCountBy("route,result,domain", MetricsPanelCatalog.DcRequests, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facSumRouteTask = QueryAsync(
                WindowCountBy("route,domain", MetricsPanelCatalog.FactoryDurationSum, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facCntRouteTask = QueryAsync(
                WindowCountBy("route,domain", MetricsPanelCatalog.FactoryDurationCount, rw, domainFilter),
                window.End, cancellationToken);
            // Per-instance (scrape label instance_id → missing becomes "undefined")
            Task<IReadOnlyList<PrometheusInstantSample>> ocInstTask = QueryAsync(
                WindowCountBy("domain,result,instance_id,served_by", MetricsPanelCatalog.OcRequests, rw, []),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> fcInstTask = QueryAsync(
                WindowCountBy("domain,result,instance_id", MetricsPanelCatalog.DcRequests, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facRunInstTask = QueryAsync(
                WindowCountBy("domain,instance_id", MetricsPanelCatalog.FactoryRuns, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facFailInstTask = QueryAsync(
                WindowCountBy("domain,instance_id", MetricsPanelCatalog.FactoryFailures, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> invInstTask = QueryAsync(
                WindowCountBy("domain,instance_id", MetricsPanelCatalog.Invalidations, rw, domainFilter),
                window.End, cancellationToken);
            // Endpoint × instance (for instance detail endpoint list)
            Task<IReadOnlyList<PrometheusInstantSample>> ocRouteInstTask = QueryAsync(
                WindowCountBy("route,result,instance_id,served_by", MetricsPanelCatalog.OcRequests, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> fcRouteInstTask = QueryAsync(
                WindowCountBy("route,result,instance_id", MetricsPanelCatalog.DcRequests, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facRunRouteTask = QueryAsync(
                WindowCountBy("route,domain", MetricsPanelCatalog.FactoryRuns, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facFailRouteTask = QueryAsync(
                WindowCountBy("route,domain", MetricsPanelCatalog.FactoryFailures, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facRunRouteInstTask = QueryAsync(
                WindowCountBy("route,instance_id", MetricsPanelCatalog.FactoryRuns, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facFailRouteInstTask = QueryAsync(
                WindowCountBy("route,instance_id", MetricsPanelCatalog.FactoryFailures, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facSumRouteInstTask = QueryAsync(
                WindowCountBy("route,instance_id", MetricsPanelCatalog.FactoryDurationSum, rw, domainFilter),
                window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> facCntRouteInstTask = QueryAsync(
                WindowCountBy("route,instance_id", MetricsPanelCatalog.FactoryDurationCount, rw, domainFilter),
                window.End, cancellationToken);
            // Peak OC rate inside the selected Range (load in-window, not Range average).
            string peakStep = PeakStep(rw);
            string peakDomQl =
                $"max_over_time(sum by (domain) (rate({MetricsPanelCatalog.OcRequests}{BuildDomainSelector(domainFilter)}[{peakStep}]))[{rw}:{peakStep}])";
            string peakRouteQl =
                $"max_over_time(sum by (route) (rate({MetricsPanelCatalog.OcRequests}{BuildDomainSelector(domainFilter)}[{peakStep}]))[{rw}:{peakStep}])";
            Task<IReadOnlyList<PrometheusInstantSample>> peakDomTask =
                QueryAsync(peakDomQl, window.End, cancellationToken);
            Task<IReadOnlyList<PrometheusInstantSample>> peakRouteTask =
                QueryAsync(peakRouteQl, window.End, cancellationToken);
            Task<FanOutResultDto<IReadOnlyList<AdminDomainConfigDto>>> cfgTask =
                _fanOut.GetDomainsAsync(cancellationToken);

            await Task.WhenAll(
                    facSumTask, facCntTask,
                    ocRouteTask, fcRouteTask, facSumRouteTask, facCntRouteTask,
                    ocInstTask, fcInstTask, facRunInstTask, facFailInstTask, invInstTask,
                    ocRouteInstTask, fcRouteInstTask,
                    facRunRouteTask, facFailRouteTask, facRunRouteInstTask, facFailRouteInstTask,
                    facSumRouteInstTask, facCntRouteInstTask,
                    peakDomTask, peakRouteTask,
                    cfgTask)
                .ConfigureAwait(false);

            // domain → instanceId → bucket
            Dictionary<string, Dictionary<string, LayerBucket>> domainInst = new(StringComparer.OrdinalIgnoreCase);
            // Select the counter generation across the whole window before filtering its domain rows.
            var allResponses = await ocInstTask.ConfigureAwait(false);
            IReadOnlyList<PrometheusInstantSample> ocInst = domainFilter.Count == 0 ? allResponses
                : allResponses.Where(s => domainFilter.Contains(Label(s.Metric, "domain"), StringComparer.Ordinal)).ToArray();
            AccumulateLayerByInstance(domainInst, ocInst, isOc: true);
            AccumulateLayerByInstance(domainInst, await fcInstTask.ConfigureAwait(false), isOc: false);
            AccumulateFactoryByKeyInstance(domainInst, await facRunInstTask.ConfigureAwait(false), failed: false, keyLabel: "domain");
            AccumulateFactoryByKeyInstance(domainInst, await facFailInstTask.ConfigureAwait(false), failed: true, keyLabel: "domain");
            AccumulateInvByInstance(domainInst, await invInstTask.ConfigureAwait(false));

            Dictionary<string, LayerBucket> domains = RollupByPrimaryKey(domainInst);
            AccumulateFactoryDuration(domains, await facSumTask.ConfigureAwait(false), await facCntTask.ConfigureAwait(false), keyLabel: "domain");

            IReadOnlyList<PrometheusInstantSample> ocRoute = await ocRouteTask.ConfigureAwait(false);
            IReadOnlyList<PrometheusInstantSample> fcRoute = await fcRouteTask.ConfigureAwait(false);
            Dictionary<string, LayerBucket> routes = new(StringComparer.Ordinal);
            AccumulateLayer(routes, ocRoute, isOc: true, keyLabel: "route");
            AccumulateLayer(routes, fcRoute, isOc: false, keyLabel: "route");
            AccumulateFactory(routes, await facRunRouteTask.ConfigureAwait(false), failed: false, keyLabel: "route");
            AccumulateFactory(routes, await facFailRouteTask.ConfigureAwait(false), failed: true, keyLabel: "route");
            AccumulateFactoryDuration(routes, await facSumRouteTask.ConfigureAwait(false), await facCntRouteTask.ConfigureAwait(false), keyLabel: "route");

            // route → instanceId → bucket
            Dictionary<string, Dictionary<string, LayerBucket>> routeInst = new(StringComparer.Ordinal);
            var ocRouteInst = await ocRouteInstTask.ConfigureAwait(false);
            AccumulateLayerByKeyInstance(routeInst, ocRouteInst, isOc: true, keyLabel: "route");
            AccumulateLayerByKeyInstance(routeInst, await fcRouteInstTask.ConfigureAwait(false), isOc: false, keyLabel: "route");
            AccumulateFactoryByKeyInstance(routeInst, await facRunRouteInstTask.ConfigureAwait(false), failed: false, keyLabel: "route");
            AccumulateFactoryByKeyInstance(routeInst, await facFailRouteInstTask.ConfigureAwait(false), failed: true, keyLabel: "route");
            AccumulateFactoryDurationByKeyInstance(
                routeInst,
                await facSumRouteInstTask.ConfigureAwait(false),
                await facCntRouteInstTask.ConfigureAwait(false),
                keyLabel: "route");

            // The HTTP response may belong to a different domain from all its reads.
            // Decide once per window so an operation-only row never inflates instance totals.
            if (allResponses.Count == 0 && ocRoute.Count == 0 && ocRouteInst.Count == 0)
            {
                EstimateLegacyCounts(domains, domainInst);
                EstimateLegacyCounts(routes, routeInst);
            }

            Dictionary<string, string?> routeDomain = new(StringComparer.Ordinal);
            foreach (PrometheusInstantSample s in ocRoute)
                PrometheusSampleHelpers.RecordRouteOwner(routeDomain, Label(s.Metric, "route"), Label(s.Metric, "domain"), s.Value);

            Dictionary<string, AdminDomainConfigDto> configByName = new(StringComparer.OrdinalIgnoreCase);
            FanOutResultDto<IReadOnlyList<AdminDomainConfigDto>> cfgFan = await cfgTask.ConfigureAwait(false);
            foreach (AdminDomainConfigDto c in cfgFan.Data ?? [])
            {
                configByName.TryAdd(c.Name, c);
            }

            bool ShowDomain(LayerBucket row) => row.Requests > 0 || row.Invalidations > 0
                || (domainFilter.Count > 0 && row.DataCacheHits + row.DataCacheMisses + row.DataCacheStale + row.DataCacheBypass > 0);

            List<AdminDomainStatsDto> domainRows = [];
            foreach ((string name, LayerBucket b) in domains.OrderByDescending(kv => kv.Value.Requests))
            {
                // Refuse path-like "domains" (legacy entity invalidation metric misuse: product-crud/products/42).
                if (string.IsNullOrEmpty(name) || name is "_" || name.Contains('/', StringComparison.Ordinal))
                    continue;

                // Zero-delta / factory-only residual samples stay out of traffic tables.
                if (!ShowDomain(b))
                    continue;

                List<AdminDomainStatsDto>? byInstance = null;
                AdminInstanceSpreadDto? spread = null;
                if (domainInst.TryGetValue(name, out Dictionary<string, LayerBucket>? instMap) && instMap.Count > 0)
                {
                    byInstance = instMap
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Where(kv => ShowDomain(kv.Value))
                        .Select(kv => ToDomain(name, kv.Value, instanceId: kv.Key))
                        .ToList();
                    if (byInstance.Count == 0)
                    {
                        byInstance = null;
                    }
                    else
                    {
                        spread = new AdminInstanceSpreadDto
                        {
                            OutputCacheHitShare = AdminStatsMath.Spread(byInstance.Select(x => x.OutputCache.HitShare)),
                            DataCacheHitShare = AdminStatsMath.Spread(byInstance.Select(x => x.DataCache.HitShare)),
                            FactoryShare = AdminStatsMath.Spread(byInstance.Select(x => x.DataCache.FactoryShare)),
                        };
                    }
                }

                configByName.TryGetValue(name, out AdminDomainConfigDto? cfg);
                string version = cfg?.Version ?? "";
                bool verRt = cfg?.VersionIsRuntimeOverride ?? false;

                AdminDomainStatsDto row = ToDomain(name, b, instanceId: null, version, verRt, byInstance, spread);
                domainRows.Add(_hints.WithHints(row, cfg));
            }

            List<AdminEndpointStatsDto> endpointRows = [];
            foreach ((string route, LayerBucket b) in routes.OrderByDescending(kv => kv.Value.Requests))
            {
                if (string.IsNullOrEmpty(route))
                    continue;
                // No traffic in this window → do not list (even if Prom still returns a 0 increase).
                if (b.Requests <= 0)
                    continue;

                routeDomain.TryGetValue(route, out string? dom);

                List<AdminEndpointStatsDto>? byInstance = null;
                AdminInstanceSpreadDto? spread = null;
                if (routeInst.TryGetValue(route, out Dictionary<string, LayerBucket>? instMap) && instMap.Count > 0)
                {
                    byInstance = instMap
                        .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                        .Where(kv => kv.Value.Requests > 0)
                        .Select(kv => ToEndpoint(route, dom, kv.Value, instanceId: kv.Key))
                        .ToList();
                    if (byInstance.Count == 0)
                    {
                        byInstance = null;
                    }
                    else
                    {
                        spread = new AdminInstanceSpreadDto
                        {
                            OutputCacheHitShare = AdminStatsMath.Spread(byInstance.Select(x => x.OutputCache.HitShare)),
                            DataCacheHitShare = AdminStatsMath.Spread(byInstance.Select(x => x.DataCache.HitShare)),
                            FactoryShare = AdminStatsMath.Spread(byInstance.Select(x => x.DataCache.FactoryShare)),
                        };
                    }
                }

                AdminEndpointStatsDto ep = ToEndpoint(route, dom, b, instanceId: null, byInstance, spread);
                endpointRows.Add(_hints.WithHints(ep));
            }

            Dictionary<string, double> peakByDomain = PeakMap(await peakDomTask.ConfigureAwait(false), "domain");
            Dictionary<string, double> peakByRoute = PeakMap(await peakRouteTask.ConfigureAwait(false), "route");

            endpointRows = endpointRows.Select(ep => new AdminEndpointStatsDto
            {
                Route = ep.Route,
                InstanceId = ep.InstanceId,
                ConfiguredDomain = ep.ConfiguredDomain,
                Requests = ep.Requests,
                PeakRequestRate = peakByRoute.TryGetValue(ep.Route, out double pr) ? pr : null,
                OutputCache = ep.OutputCache,
                DataCache = ep.DataCache,
                Pipeline = ep.Pipeline,
                ByInstance = ep.ByInstance,
                InstanceSpread = ep.InstanceSpread,
                Hints = ep.Hints,
                Impact = ep.Impact,
            }).ToList();

            // Nest endpoints under domains for detail convenience
            Dictionary<string, List<AdminEndpointStatsDto>> byDom = new(StringComparer.OrdinalIgnoreCase);
            foreach (AdminEndpointStatsDto ep in endpointRows)
            {
                string d = ep.ConfiguredDomain ?? "";
                if (d.Length == 0)
                    continue;
                if (!byDom.TryGetValue(d, out List<AdminEndpointStatsDto>? list))
                {
                    list = [];
                    byDom[d] = list;
                }

                list.Add(ep);
            }

            domainRows = domainRows.Select(d =>
            {
                IReadOnlyList<AdminEndpointStatsDto> eps = byDom.TryGetValue(d.Name, out List<AdminEndpointStatsDto>? list)
                    ? list
                    : Array.Empty<AdminEndpointStatsDto>();
                return new AdminDomainStatsDto
                {
                    Name = d.Name,
                    InstanceId = d.InstanceId,
                    Version = d.Version,
                    VersionIsRuntimeOverride = d.VersionIsRuntimeOverride,
                    SchedulePhase = d.SchedulePhase,
                    Invalidations = d.Invalidations,
                    Requests = d.Requests,
                    PeakRequestRate = peakByDomain.TryGetValue(d.Name, out double pd) ? pd : null,
                    OutputCache = d.OutputCache,
                    DataCache = d.DataCache,
                    Pipeline = d.Pipeline,
                    Impact = d.Impact,
                    Hints = d.Hints,
                    ByInstance = d.ByInstance,
                    InstanceSpread = d.InstanceSpread,
                    Endpoints = eps,
                };
            }).ToList();

            // Include unresolved responses even though "_" is not a navigable domain.
            var instanceTotals = domainInst.Values.SelectMany(rows => rows)
                .GroupBy(row => row.Key, StringComparer.Ordinal)
                .Select(group =>
                {
                    LayerBucket total = group.Aggregate(new LayerBucket(), (sum, row) => sum.Add(row.Value));
                    return new WindowInstanceTotal(group.Key, total.Requests, total.BuildLayers().Pipeline);
                })
                .OrderBy(row => row.InstanceId, StringComparer.Ordinal)
                .ToArray();

            LayerBucket cluster = domains.Values.Aggregate(new LayerBucket(), (a, b) => a.Add(b));
            (long req, AdminLayerDto? oc, AdminDataCacheLayerDto? fc, AdminPipelineDto? pipe) = cluster.BuildLayers();
            CacheImpactKpiDto impact = ImpactMath.Compute(
                req,
                cluster.FactoryRequests,
                cluster.FactoryDurationSumMs,
                cluster.FactoryDurationCount);
            // Sum per-domain estimates so cluster EFTS matches the domains table
            // (blended cluster avg distorts when domains have different factory costs).
            double domainTimeSavedSum = domainRows
                .Sum(d => d.Impact?.EstFactoryTimeSavedMs ?? 0);
            if (domainRows.Count > 0)
                impact = ImpactMath.WithEstTimeSaved(impact, domainTimeSavedSum);

            IReadOnlyList<AdminHintDto> allHints = HintEngine.CollectFromStats(domainRows, endpointRows);
            AdminHintSummaryDto hintSummary = HintEngine.Summarize(allHints);

            bool noData = req == 0 && domainRows.Count == 0;

            return new WindowStatsDto
            {
                Status = MetricsStoreStatusCodes.Connected,
                Range = window.RangeLabel,
                FromUtc = window.Start,
                ToUtc = window.End,
                QueriedAtUtc = now,
                StatsWindow = statsWindow,
                InstanceTotals = instanceTotals,
                TotalRequests = req,
                TotalInvalidations = domains.Values.Sum(d => d.Invalidations),
                OutputCacheHitShare = oc.HitShare,
                DataCacheHitShare = fc.HitShare,
                FactoryShare = fc.FactoryShare,
                Pipeline = pipe,
                Impact = impact,
                Domains = domainRows,
                Endpoints = endpointRows,
                NoData = noData,
                HintSummary = hintSummary,
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException or TimeoutException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Empty(MetricsStoreStatusCodes.Disconnected, window, now, statsWindow, ex.Message);
        }
    }

    private async Task<IReadOnlyList<PrometheusInstantSample>> QueryAsync(
        string promQl,
        DateTimeOffset at,
        CancellationToken cancellationToken) =>
        await _client.QueryInstantAsync(promQl, at, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Count of events in the selected window for a counter (or histogram sum/count).
    /// Delegates to <see cref="MetricsPanelCatalog.BuildWindowCountPromQl"/>.
    /// </summary>
    private static string WindowCountBy(
        string byLabels,
        string metric,
        string rangeDuration,
        IReadOnlyList<string> domainFilter) =>
        MetricsPanelCatalog.BuildWindowCountPromQl(
            byLabels,
            metric + BuildDomainSelector(domainFilter),
            rangeDuration);

    private static string BuildDomainSelector(IReadOnlyList<string> domains) =>
        MetricsPanelCatalog.BuildLabelSelector(domains, null, null);

    private static void AccumulateLayer(
        Dictionary<string, LayerBucket> map,
        IReadOnlyList<PrometheusInstantSample> samples,
        bool isOc,
        string keyLabel)
    {
        foreach (PrometheusInstantSample s in samples)
        {
            string key = Label(s.Metric, keyLabel);
            if (key.Length == 0)
                continue;
            ApplyResult(GetOrAdd(map, key), s, isOc);
        }
    }

    private static void AccumulateLayerByInstance(
        Dictionary<string, Dictionary<string, LayerBucket>> map,
        IReadOnlyList<PrometheusInstantSample> samples,
        bool isOc) =>
        AccumulateLayerByKeyInstance(map, samples, isOc, keyLabel: "domain");

    /// <summary>
    /// Groups samples by primary key label (domain or route) then <c>instance_id</c>.
    /// </summary>
    private static void AccumulateLayerByKeyInstance(
        Dictionary<string, Dictionary<string, LayerBucket>> map,
        IReadOnlyList<PrometheusInstantSample> samples,
        bool isOc,
        string keyLabel)
    {
        foreach (PrometheusInstantSample s in samples)
        {
            string key = Label(s.Metric, keyLabel);
            if (key.Length == 0)
                continue;
            string inst = InstanceId(s.Metric);
            ApplyResult(GetOrAddNested(map, key, inst), s, isOc);
        }
    }

    private static void AccumulateFactoryDurationByKeyInstance(
        Dictionary<string, Dictionary<string, LayerBucket>> map,
        IReadOnlyList<PrometheusInstantSample> sums,
        IReadOnlyList<PrometheusInstantSample> counts,
        string keyLabel)
    {
        foreach (PrometheusInstantSample s in sums)
        {
            string key = Label(s.Metric, keyLabel);
            if (key.Length == 0 || s.Value is not double v || v <= 0)
                continue;
            string inst = InstanceId(s.Metric);
            GetOrAddNested(map, key, inst).FactoryDurationSumMs += v;
        }

        foreach (PrometheusInstantSample s in counts)
        {
            string key = Label(s.Metric, keyLabel);
            if (key.Length == 0)
                continue;
            long n = ToCount(s.Value);
            if (n == 0)
                continue;
            string inst = InstanceId(s.Metric);
            GetOrAddNested(map, key, inst).FactoryDurationCount += n;
        }
    }

    private static void AccumulateInv(
        Dictionary<string, LayerBucket> map,
        IReadOnlyList<PrometheusInstantSample> samples)
    {
        foreach (PrometheusInstantSample s in samples)
        {
            string key = Label(s.Metric, "domain");
            if (key.Length == 0)
                continue;
            long n = ToCount(s.Value);
            if (n == 0)
                continue;
            GetOrAdd(map, key).Invalidations += n;
        }
    }

    private static void AccumulateInvByInstance(
        Dictionary<string, Dictionary<string, LayerBucket>> map,
        IReadOnlyList<PrometheusInstantSample> samples)
    {
        foreach (PrometheusInstantSample s in samples)
        {
            string domain = Label(s.Metric, "domain");
            if (domain.Length == 0)
                continue;
            string inst = InstanceId(s.Metric);
            long n = ToCount(s.Value);
            if (n == 0)
                continue;
            GetOrAddNested(map, domain, inst).Invalidations += n;
        }
    }

    private static void AccumulateFactoryDuration(
        Dictionary<string, LayerBucket> map,
        IReadOnlyList<PrometheusInstantSample> sums,
        IReadOnlyList<PrometheusInstantSample> counts,
        string keyLabel)
    {
        foreach (PrometheusInstantSample s in sums)
        {
            string key = Label(s.Metric, keyLabel);
            if (key.Length == 0 || s.Value is not double v || v <= 0)
                continue;
            GetOrAdd(map, key).FactoryDurationSumMs += v;
        }

        foreach (PrometheusInstantSample s in counts)
        {
            string key = Label(s.Metric, keyLabel);
            if (key.Length == 0)
                continue;
            long n = ToCount(s.Value);
            if (n == 0)
                continue;
            GetOrAdd(map, key).FactoryDurationCount += n;
        }
    }

    private static void ApplyResult(LayerBucket b, PrometheusInstantSample s, bool isOc)
    {
        string result = Label(s.Metric, "result").ToLowerInvariant();
        long n = ToCount(s.Value);
        if (n == 0)
            return;

        b.RecordResult(isOc, result, Label(s.Metric, "served_by"), n);
    }

    private static void AccumulateFactory(
        Dictionary<string, LayerBucket> map,
        IReadOnlyList<PrometheusInstantSample> samples,
        bool failed,
        string keyLabel)
    {
        foreach (PrometheusInstantSample sample in samples)
        {
            string key = Label(sample.Metric, keyLabel);
            if (key.Length == 0)
                continue;

            long count = ToCount(sample.Value);
            if (failed)
                GetOrAdd(map, key).FactoryFailures += count;
            else
                GetOrAdd(map, key).FactoryRuns += count;
        }
    }

    private static void AccumulateFactoryByKeyInstance(
        Dictionary<string, Dictionary<string, LayerBucket>> map,
        IReadOnlyList<PrometheusInstantSample> samples,
        bool failed,
        string keyLabel)
    {
        foreach (PrometheusInstantSample sample in samples)
        {
            string key = Label(sample.Metric, keyLabel);
            if (key.Length == 0)
                continue;

            string instance = InstanceId(sample.Metric);
            LayerBucket bucket = GetOrAddNested(map, key, instance);
            long count = ToCount(sample.Value);
            if (failed)
                bucket.FactoryFailures += count;
            else
                bucket.FactoryRuns += count;
        }
    }

    private static void EstimateLegacyCounts(Dictionary<string, LayerBucket> totals,
        Dictionary<string, Dictionary<string, LayerBucket>> instances)
    {
        foreach (var rows in instances.Values)
        {
            foreach (LayerBucket bucket in rows.Values)
                bucket.EstimateLegacyRequests();
        }
        foreach ((string key, LayerBucket total) in totals)
            total.EstimateLegacyRequests(instances.GetValueOrDefault(key)?.Values);
    }

    /// <summary>Sum nested instance buckets into one bucket per primary key (domain or route).</summary>
    private static Dictionary<string, LayerBucket> RollupByPrimaryKey(
        Dictionary<string, Dictionary<string, LayerBucket>> nested)
    {
        Dictionary<string, LayerBucket> map = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, Dictionary<string, LayerBucket> instMap) in nested)
        {
            LayerBucket rolled = new();
            foreach (LayerBucket b in instMap.Values)
                rolled.Add(b);
            map[key] = rolled;
        }

        return map;
    }

    private static LayerBucket GetOrAdd(Dictionary<string, LayerBucket> map, string key)
    {
        if (!map.TryGetValue(key, out LayerBucket? b))
        {
            b = new LayerBucket();
            map[key] = b;
        }

        return b;
    }

    private static LayerBucket GetOrAddNested(
        Dictionary<string, Dictionary<string, LayerBucket>> map,
        string key,
        string instance)
    {
        if (!map.TryGetValue(key, out Dictionary<string, LayerBucket>? instances))
        {
            instances = new Dictionary<string, LayerBucket>(StringComparer.Ordinal);
            map[key] = instances;
        }

        return GetOrAdd(instances, instance);
    }

    private static AdminDomainStatsDto ToDomain(
        string name,
        LayerBucket b,
        string? instanceId = null,
        string version = "",
        bool versionIsRuntimeOverride = false,
        IReadOnlyList<AdminDomainStatsDto>? byInstance = null,
        AdminInstanceSpreadDto? spread = null)
    {
        (long req, AdminLayerDto? outputCache, AdminDataCacheLayerDto? dataCache, AdminPipelineDto? pipe) = b.BuildLayers();
        return new AdminDomainStatsDto
        {
            Name = name,
            InstanceId = instanceId,
            Version = version,
            VersionIsRuntimeOverride = versionIsRuntimeOverride,
            SchedulePhase = null,
            Invalidations = b.Invalidations,
            Requests = req,
            OutputCache = outputCache,
            DataCache = dataCache,
            Pipeline = pipe,
            Impact = ImpactMath.Compute(req, b.FactoryRequests, b.FactoryDurationSumMs, b.FactoryDurationCount),
            Endpoints = [],
            Hints = [],
            ByInstance = byInstance,
            InstanceSpread = spread,
        };
    }

    private static AdminEndpointStatsDto ToEndpoint(
        string route,
        string? domain,
        LayerBucket b,
        string? instanceId = null,
        IReadOnlyList<AdminEndpointStatsDto>? byInstance = null,
        AdminInstanceSpreadDto? spread = null)
    {
        (long req, AdminLayerDto? outputCache, AdminDataCacheLayerDto? dataCache, AdminPipelineDto? pipe) = b.BuildLayers();
        return new AdminEndpointStatsDto
        {
            Route = route,
            InstanceId = instanceId,
            ConfiguredDomain = string.IsNullOrEmpty(domain) ? null : domain,
            Requests = req,
            OutputCache = outputCache,
            DataCache = dataCache,
            Pipeline = pipe,
            Impact = ImpactMath.Compute(req, b.FactoryRequests, b.FactoryDurationSumMs, b.FactoryDurationCount),
            ByInstance = byInstance,
            InstanceSpread = spread,
            Hints = [],
        };
    }

    private static string Label(IReadOnlyDictionary<string, string> metric, string name) =>
        PrometheusSampleHelpers.Label(metric, name);

    private static Dictionary<string, double> PeakMap(
        IReadOnlyList<PrometheusInstantSample> samples,
        string keyLabel)
    {
        Dictionary<string, double> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (PrometheusInstantSample s in samples)
        {
            string key = Label(s.Metric, keyLabel);
            if (key.Length == 0 || s.Value is not double v || double.IsNaN(v) || double.IsInfinity(v) || v <= 0)
                continue;
            map[key] = Math.Max(map.GetValueOrDefault(key), v);
        }

        return map;
    }

    /// <summary>
    /// Prefer scrape/resource label <c>instance_id</c>; missing → <see cref="MetricsWindow.UndefinedInstanceId"/>.
    /// </summary>
    private static string InstanceId(IReadOnlyDictionary<string, string> metric)
    {
        if (metric.TryGetValue(MetricsPanelCatalog.InstanceIdLabel, out string? v) && !string.IsNullOrWhiteSpace(v))
            return v.Trim();
        // Some scrapes only have Prometheus "instance" (host:port) — still better than collapsing silently.
        if (metric.TryGetValue("instance", out string? host) && !string.IsNullOrWhiteSpace(host))
            return host.Trim();
        return MetricsWindow.UndefinedInstanceId;
    }

    private static long ToCount(double? v) => PrometheusSampleHelpers.ToCount(v);

    private static IReadOnlyList<string> ParseCsv(string? csv)
    {
        // SPA may send domains=__none__ for "explicitly empty" multi-select.
        if (string.Equals(csv, "__none__", StringComparison.Ordinal))
            return [];
        return PrometheusSampleHelpers.ParseCsv(csv);
    }

    /// <summary>
    /// One minute up to a day, then range / 1,440 so a long range costs about 1,440 points per series
    /// (7 days at one minute would be 10,080). The rate window grows with the step so no sample is skipped.
    /// </summary>
    internal static string PeakStep(string promRange) =>
        $"{Math.Max(60, (MetricsRange.ParseStepSeconds(promRange) + 1439) / 1440)}s";

    private static WindowStatsDto Empty(
        string status,
        MetricsWindow window,
        DateTimeOffset now,
        string statsWindow,
        string? error) =>
        new()
        {
            Status = status,
            Range = window.RangeLabel,
            FromUtc = window.Start,
            ToUtc = window.End,
            QueriedAtUtc = now,
            Error = error,
            StatsWindow = statsWindow,
            Domains = [],
            Endpoints = [],
            NoData = true,
            HintSummary = new AdminHintSummaryDto(),
        };
}
