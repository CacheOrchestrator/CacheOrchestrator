using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.AdminConsole.Services.Metrics;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.AdminConsole.UnitTests;

public class MetricsQueryServiceTests
{
    [Fact]
    public async Task GetStatus_not_configured_when_disabled()
    {
        MetricsQueryService svc = CreateService(new MetricsStoreOptions { Enabled = false });
        MetricsStatusDto status = await svc.GetStatusAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.NotConfigured, status.Status);
    }

    [Fact]
    public async Task GetStatus_not_configured_when_no_url()
    {
        MetricsQueryService svc = CreateService(new MetricsStoreOptions
        {
            Enabled = true,
            BaseUrl = "  ",
        });
        MetricsStatusDto status = await svc.GetStatusAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.NotConfigured, status.Status);
    }

    [Fact]
    public async Task GetSeries_returns_empty_when_not_configured()
    {
        MetricsQueryService svc = CreateService(new MetricsStoreOptions { Enabled = false });
        MetricsSeriesResponseDto series = await svc.GetSeriesAsync(
            "1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.NotConfigured, series.Status);
        Assert.Empty(series.Panels);
    }

    [Fact]
    public async Task GetStatus_connected_when_probe_ok()
    {
        FakeMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 12 },
        };
        MetricsQueryService svc = CreateService(
            new MetricsStoreOptions
            {
                Enabled = true,
                Provider = "Prometheus",
                BaseUrl = "http://prometheus:9090",
            },
            client);

        MetricsStatusDto status = await svc.GetStatusAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.Connected, status.Status);
        Assert.Equal("prometheus:9090", status.Host);
        Assert.Equal(12, status.LatencyMs);
    }

    [Fact]
    public async Task GetSeries_maps_matrix_to_panels()
    {
        FakeMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            Matrix =
            [
                new PrometheusMatrixSeries
                {
                    Metric = new Dictionary<string, string> { ["domain"] = "catalog" },
                    Points =
                    [
                        new MetricsPointDto { T = 100, V = 0.5 },
                        new MetricsPointDto { T = 130, V = 0.7 },
                    ],
                },
            ],
        };

        MetricsQueryService svc = CreateService(
            new MetricsStoreOptions
            {
                Enabled = true,
                BaseUrl = "http://localhost:9090",
            },
            client);

        MetricsSeriesResponseDto series = await svc.GetSeriesAsync(
            "1h", "request_rate", null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.Connected, series.Status);
        Assert.Single(series.Panels);
        Assert.Equal("request_rate", series.Panels[0].Id);
        Assert.Equal("catalog", series.Panels[0].Series[0].Name);
        Assert.Equal(2, series.Panels[0].Series[0].Points.Count);
        Assert.Contains("rate(", client.LastPromQl ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSummary_not_configured()
    {
        MetricsQueryService svc = CreateService(new MetricsStoreOptions { Enabled = false });
        MetricsSummaryDto summary = await svc.GetSummaryAsync(
            "1h", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.NotConfigured, summary.Status);
        Assert.Null(summary.RequestRate);
    }

    [Fact]
    public async Task GetSummary_maps_instant_values()
    {
        FakeMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            InstantHandler = _ =>
            [
                new PrometheusInstantSample
                {
                    Metric = new Dictionary<string, string>(),
                    Value = 3.5,
                },
            ],
        };
        MetricsQueryService svc = CreateService(
            new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" },
            client);

        MetricsSummaryDto summary = await svc.GetSummaryAsync(
            "15m", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.Connected, summary.Status);
        Assert.Equal(3.5, summary.RequestRate);
        Assert.False(summary.NoData);
    }

    [Fact]
    public async Task GetSeries_absolute_range_sets_from_to()
    {
        FakeMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            Matrix = [],
        };
        MetricsQueryService svc = CreateService(
            new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" },
            client);

        string from = "2026-01-01T00:00:00Z";
        string to = "2026-01-01T01:00:00Z";
        MetricsSeriesResponseDto series = await svc.GetSeriesAsync(
            range: null,
            panels: "request_rate",
            domains: null,
            instances: null,
            routes: null,
            from: from,
            to: to,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(MetricsStoreStatusCodes.Connected, series.Status);
        Assert.Equal("custom", series.Range);
        Assert.Equal(DateTimeOffset.Parse(from), series.FromUtc);
        Assert.Equal(DateTimeOffset.Parse(to), series.ToUtc);
        Assert.NotNull(client.LastRangeStart);
        Assert.NotNull(client.LastRangeEnd);
    }

    [Fact]
    public async Task GetSeries_relative_range_snaps_query_bounds_to_step()
    {
        FakeMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            Matrix = [],
        };
        var clock = new TestMutableTimeProvider(new DateTimeOffset(2026, 3, 18, 12, 00, 37, TimeSpan.Zero));
        MetricsQueryService svc = CreateService(
            new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" },
            client,
            clock);

        MetricsSeriesResponseDto series = await svc.GetSeriesAsync(
            "1h", "request_rate", null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(MetricsStoreStatusCodes.Connected, series.Status);
        Assert.Equal("30s", series.Step);
        Assert.Equal(new DateTimeOffset(2026, 3, 18, 12, 00, 30, TimeSpan.Zero), series.ToUtc);
        Assert.Equal(new DateTimeOffset(2026, 3, 18, 11, 00, 30, TimeSpan.Zero), series.FromUtc);
        Assert.Equal(series.FromUtc, client.LastRangeStart);
        Assert.Equal(series.ToUtc, client.LastRangeEnd);

        clock.Advance(TimeSpan.FromSeconds(5));
        MetricsSeriesResponseDto again = await svc.GetSeriesAsync(
            "1h", "request_rate", null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(series.FromUtc, again.FromUtc);
        Assert.Equal(series.ToUtc, again.ToUtc);
    }

    [Fact]
    public async Task GetSeries_unknown_panel_only_FallsBackToDefaultPanels()
    {
        FakeMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
        };
        MetricsQueryService svc = CreateService(
            new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" },
            client);

        // ParsePanelList drops unknown ids and falls back to the default Metrics page set.
        MetricsSeriesResponseDto series = await svc.GetSeriesAsync(
            "1h", "not_a_real_panel", null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.Connected, series.Status);
        Assert.Equal(MetricsPanelCatalog.DefaultPagePanels.Count, series.Panels.Count);
        Assert.DoesNotContain(series.Panels, p => p.Id == "not_a_real_panel");
    }

    [Fact]
    public async Task GetSeries_query_failure_sets_panel_warning()
    {
        FakeMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            RangeThrows = new InvalidOperationException("prom boom"),
        };
        MetricsQueryService svc = CreateService(
            new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" },
            client);

        MetricsSeriesResponseDto series = await svc.GetSeriesAsync(
            "1h", "request_rate", null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(series.Panels);
        Assert.Equal("prom boom", series.Panels[0].Warning);
        Assert.Empty(series.Panels[0].Series);
    }

    private static MetricsQueryService CreateService(
        MetricsStoreOptions metrics,
        IMetricsQueryClient? client = null,
        TimeProvider? time = null)
    {
        AdminConsoleOptions opts = new() { Metrics = metrics };
        return new MetricsQueryService(
            client ?? new FakeMetricsClient(),
            Microsoft.Extensions.Options.Options.Create(opts),
            time ?? TimeProvider.System);
    }

    private sealed class FakeMetricsClient : IMetricsQueryClient
    {
        public MetricsProbeResult Probe { get; set; } = new() { Succeeded = false, Error = "n/a" };
        public IReadOnlyList<PrometheusMatrixSeries> Matrix { get; set; } = [];
        public Func<string, IReadOnlyList<PrometheusInstantSample>> InstantHandler { get; set; } = _ => [];
        public Exception? RangeThrows { get; set; }
        public bool FailFirstRangeOnly { get; set; }
        private int _rangeCalls;
        public List<DateTimeOffset?> InstantTimes { get; } = [];
        public List<string> InstantQueries { get; } = [];
        public string? LastPromQl { get; private set; }
        public DateTimeOffset? LastRangeStart { get; private set; }
        public DateTimeOffset? LastRangeEnd { get; private set; }

        public Task<MetricsProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Probe);

        public Task<IReadOnlyList<PrometheusMatrixSeries>> QueryRangeAsync(
            string promQl,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            string step,
            CancellationToken cancellationToken = default)
        {
            LastPromQl = promQl;
            LastRangeStart = startUtc;
            LastRangeEnd = endUtc;
            if (RangeThrows is not null && (!FailFirstRangeOnly || Interlocked.Increment(ref _rangeCalls) == 1))
                throw RangeThrows;
            return Task.FromResult(Matrix);
        }

        public Task<IReadOnlyList<PrometheusInstantSample>> QueryInstantAsync(
            string promQl,
            DateTimeOffset? timeUtc = null,
            CancellationToken cancellationToken = default)
        {
            InstantTimes.Add(timeUtc);
            InstantQueries.Add(promQl);
            return Task.FromResult(InstantHandler(promQl));
        }
    }

    [Fact]
    public async Task RouteConstraint_RetainsComma()
    {
        FakeMetricsClient client = new() { Probe = new MetricsProbeResult { Succeeded = true } };
        var service = CreateService(new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        await service.GetSeriesAsync("1h", "request_rate", null, routes: "GET /products/{id:range(1,10)},GET /other",
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("1,10", client.LastPromQl);
        Assert.Contains("|GET /other", client.LastPromQl);
    }

    [Theory]
    [InlineData("1735657200", "1735693200")]
    [InlineData("1735689600", "1735693200")]
    [InlineData("2025-01-01T01:00:07+01:00", "2025-01-01T02:00:13+01:00")]
    [InlineData(null, null)]
    public async Task Summary_QueriesAllFiveKpisAtTheDisplayedEnd(string? from, string? to)
    {
        FakeMetricsClient client = new()
        {
            Probe = new() { Succeeded = true },
            InstantHandler = _ => [new PrometheusInstantSample { Metric = new Dictionary<string, string>(), Value = 3.5 }]
        };
        var service = CreateService(new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var summary = await service.GetSummaryAsync("1h", from, to, TestContext.Current.CancellationToken);
        Assert.Equal(3.5, summary.RequestRate);
        Assert.Equal(5, client.InstantTimes.Count);
        if (from is not null)
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1735693200), summary.ToUtc);
        Assert.All(client.InstantTimes, time => Assert.Equal(summary.ToUtc, time));
        string interval = from is null ? "1h" : $"{(summary.ToUtc!.Value - summary.FromUtc!.Value).TotalSeconds}s";
        Assert.All(client.InstantQueries, query => Assert.Contains($"[{interval}]", query));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueryTimeout_IsolatedFromHealthyPanelsAndCallerCancellation(bool summary)
    {
        var timeout = new TaskCanceledException("Query timed out", new TimeoutException());
        var client = new FakeMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = _ => throw timeout,
            RangeThrows = timeout,
            FailFirstRangeOnly = false
        };
        var service = CreateService(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        async Task Query(CancellationToken token)
        {
            if (summary)
            {
                var response = await service.GetSummaryAsync("1h", null, null, token);
                Assert.Equal(MetricsStoreStatusCodes.Disconnected, response.Status);
                Assert.Contains("timed out", response.Error);
            }
            else
            {
                var response = await service.GetSeriesAsync("1h", "request_rate,oc_hit_share", null, cancellationToken: token);
                Assert.Equal(2, response.Panels.Count);
                Assert.Single(response.Panels, p => p.QueryFailed);
                Assert.Single(response.Panels, p => !p.QueryFailed);
            }
        }
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Query(source.Token));
        client.FailFirstRangeOnly = true;
        await Query(TestContext.Current.CancellationToken);
    }
}
