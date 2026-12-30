using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.AdminConsole.Services;
using CacheOrchestrator.AdminConsole.Services.Hints;
using CacheOrchestrator.AdminConsole.Services.Metrics;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.AdminConsole.UnitTests;

public class MetricsWindowStatsServiceTests
{
    [Fact]
    public async Task GetAsync_NotConfigured_ReturnsEnvelope()
    {
        MetricsWindowStatsService sut = CreateSut(
            metrics: new MetricsStoreOptions { Enabled = false },
            client: new ScriptedMetricsClient());

        WindowStatsDto result = await sut.GetAsync(
            "1h", null, null, cancellationToken: TestContext.Current.CancellationToken);

        result.Status.Should().Be(MetricsStoreStatusCodes.NotConfigured);
        result.Domains.Should().BeEmpty();
        result.Endpoints.Should().BeEmpty();
        result.NoData.Should().BeTrue();
    }

    [Theory]
    [InlineData("3600s", "60s")]
    [InlineData("86400s", "60s")]
    [InlineData("604800s", "420s")]
    public void PeakStep_GrowsWithTheRange(string range, string expected) =>
        MetricsWindowStatsService.PeakStep(range).Should().Be(expected);

    [Fact]
    public async Task GetAsync_RelativeRange_EndsNowAndNotOnTheStepGrid()
    {
        // A 7-day range has a step of several minutes; its totals must still include the last minutes.
        DateTimeOffset now = new(2030, 1, 1, 11, 18, 37, TimeSpan.Zero);
        ScriptedMetricsClient client = new() { Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 } };
        MetricsWindowStatsService sut = CreateSut(
            new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client, time: new TestMutableTimeProvider(now));

        WindowStatsDto result = await sut.GetAsync("7d", null, null, cancellationToken: TestContext.Current.CancellationToken);

        result.ToUtc.Should().Be(now);
        result.FromUtc.Should().Be(now.AddDays(-7));
    }

    [Fact]
    public async Task GetAsync_RepeatedWithinThreeSeconds_DoesNotQueryAgain()
    {
        int queries = 0;
        ScriptedMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            InstantHandler = _ =>
            {
                Interlocked.Increment(ref queries);
                return [];
            }
        };
        MetricsWindowStatsService sut = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);

        await sut.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        int first = queries;
        await sut.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        queries.Should().Be(first);
        await sut.GetAsync("6h", null, null, cancellationToken: TestContext.Current.CancellationToken);

        first.Should().BeGreaterThan(0);
        queries.Should().Be(first * 2, "another range is another request");
    }

    [Fact]
    public async Task GetAsync_Connected_MergesDomainAndEndpointWindowCounts()
    {
        ScriptedMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            InstantHandler = promQl =>
            {
                if (promQl.StartsWith("max_over_time(", StringComparison.Ordinal))
                    return [];

                // Domain tables roll up from per-instance series.
                if (promQl.Contains(MetricsPanelCatalog.OcRequests, StringComparison.Ordinal)
                    && promQl.Contains("sum by (domain,result,instance_id,served_by)", StringComparison.Ordinal))
                {
                    return
                    [
                        Sample(40, ("domain", "catalog"), ("result", "hit"), ("instance_id", "app-1")),
                        Sample(10, ("domain", "catalog"), ("result", "miss"), ("instance_id", "app-1")),
                    ];
                }

                if (promQl.Contains(MetricsPanelCatalog.DcRequests, StringComparison.Ordinal)
                    && promQl.Contains("sum by (domain,result,instance_id)", StringComparison.Ordinal))
                {
                    return
                    [
                        Sample(8, ("domain", "catalog"), ("result", "hit"), ("instance_id", "app-1")),
                        Sample(2, ("domain", "catalog"), ("result", "miss"), ("instance_id", "app-1")),
                    ];
                }

                if (promQl.Contains(MetricsPanelCatalog.OcRequests, StringComparison.Ordinal)
                    && promQl.Contains("sum by (route,result,domain,served_by)", StringComparison.Ordinal))
                {
                    return
                    [
                        Sample(40, ("route", "GET /api/catalog"), ("domain", "catalog"), ("result", "hit")),
                        Sample(10, ("route", "GET /api/catalog"), ("domain", "catalog"), ("result", "miss")),
                    ];
                }

                if (promQl.Contains(MetricsPanelCatalog.DcRequests, StringComparison.Ordinal)
                    && promQl.Contains("sum by (route,result,domain)", StringComparison.Ordinal))
                {
                    return
                    [
                        Sample(8, ("route", "GET /api/catalog"), ("domain", "catalog"), ("result", "hit")),
                        Sample(2, ("route", "GET /api/catalog"), ("domain", "catalog"), ("result", "miss")),
                    ];
                }

                if (promQl.Contains(MetricsPanelCatalog.FactoryRuns, StringComparison.Ordinal)
                    && promQl.Contains("sum by (domain,instance_id)", StringComparison.Ordinal))
                {
                    return [Sample(2, ("domain", "catalog"), ("instance_id", "app-1"))];
                }

                if (promQl.Contains(MetricsPanelCatalog.FactoryRuns, StringComparison.Ordinal)
                    && promQl.Contains("sum by (route,domain)", StringComparison.Ordinal))
                {
                    return [Sample(2, ("route", "GET /api/catalog"), ("domain", "catalog"))];
                }

                if (promQl.Contains(MetricsPanelCatalog.FactoryRuns, StringComparison.Ordinal)
                    && promQl.Contains("sum by (route,instance_id)", StringComparison.Ordinal))
                {
                    return [Sample(2, ("route", "GET /api/catalog"), ("instance_id", "app-1"))];
                }

                // Invalidations / factory / by-instance extras → empty
                return [];
            },
        };

        MetricsWindowStatsService sut = CreateSut(
            metrics: new MetricsStoreOptions
            {
                Enabled = true,
                Provider = "Prometheus",
                BaseUrl = "http://prometheus:9090",
            },
            client,
            domains:
            [
                new AdminDomainConfigDto
                {
                    Name = "catalog",
                    Version = "v1",
                    DataCacheInstanceName = "default",
                },
            ]);

        WindowStatsDto result = await sut.GetAsync(
            "1h", null, null, cancellationToken: TestContext.Current.CancellationToken);

        result.Status.Should().Be(MetricsStoreStatusCodes.Connected);
        result.NoData.Should().BeFalse();
        result.TotalRequests.Should().Be(50);
        result.Domains.Should().ContainSingle(d => d.Name == "catalog" && d.Requests == 50);
        result.Domains[0].DataCache.FactoryRuns.Should().Be(2);
        result.Endpoints.Should().ContainSingle(e =>
            e.Route == "GET /api/catalog" && e.ConfiguredDomain == "catalog" && e.Requests == 50);
        result.Domains[0].Version.Should().Be("v1");
    }

    [Fact]
    public async Task MultiReadWindow_RollsUpRequestOutcomesIndependentlyOfOperations()
    {
        ScriptedMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true },
            InstantHandler = query =>
            {
                if (!query.Contains("sum by (domain,"))
                    return [];
                PrometheusInstantSample Row(int n, string result, string source) => Sample(n,
                    ("domain", "catalog"), ("instance_id", "a"), ("result", result), ("served_by", source));
                if (query.Contains("served_by"))
                    return [Row(1, "miss", "dc"), Row(2, "miss", "factory")];
                if (query.Contains(MetricsPanelCatalog.DcRequests))
                    return [Row(3, "hit", ""), Row(3, "miss", "")];
                if (query.Contains(MetricsPanelCatalog.FactoryRuns))
                    return [Row(3, "miss", "")];
                return [];
            }
        };
        var service = CreateSut(new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var window = await service.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        var domain = Assert.Single(window.Domains);
        Assert.Equal(3, window.TotalRequests);
        Assert.Equal(3, domain.DataCache.FactoryRuns);
        Assert.Equal(3, domain.DataCache.Hits);
        Assert.Equal(2d / 3, window.FactoryShare);
        Assert.Equal(2d / 3, domain.Impact!.FactoryShare);
        Assert.Equal(1d / 3, domain.Pipeline.DataCacheHitShare);
        Assert.Equal(0, domain.Pipeline.OtherShare);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeparateDomains_UseOperationEstimatesOnlyWithoutHttpTraffic(bool hasResponses)
    {
        ScriptedMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true },
            InstantHandler = query =>
            {
                if (!query.Contains("sum by (domain,") || query.StartsWith("max_over_time(", StringComparison.Ordinal))
                    return [];
                PrometheusInstantSample Row(string domain, int n, string result, string source = "") =>
                    Sample(n, ("domain", domain), ("instance_id", "a"), ("result", result), ("served_by", source));
                if (hasResponses && query.Contains("served_by"))
                    return [Row("pages", 1, "off", "dc"), Row("pages", 3, "off", "factory")];
                if (query.Contains(MetricsPanelCatalog.DcRequests))
                    return [Row("products", 4, "hit"), Row("products", 4, "miss")];
                if (query.Contains(MetricsPanelCatalog.FactoryRuns))
                    return [Row("products", 4, "miss")];
                return [];
            }
        };
        var service = CreateSut(new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var window = await service.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        var instanceRows = window.Domains.SelectMany(d => d.ByInstance!).ToList();
        Assert.Equal(hasResponses ? 4 : 8, window.TotalRequests);
        Assert.Equal(window.TotalRequests, instanceRows.Sum(r => r.Requests));
        Assert.Equal(hasResponses ? .75 : .5, window.FactoryShare);
        Assert.Equal(window.FactoryShare, Assert.Single(instanceRows).Pipeline.FactoryShare);
    }

    [Fact]
    public async Task GetAsync_ZeroTrafficSamples_AreDroppedFromTables()
    {
        ScriptedMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            InstantHandler = promQl =>
            {
                if (promQl.Contains(MetricsPanelCatalog.OcRequests, StringComparison.Ordinal)
                    && promQl.Contains("sum by (domain,result,instance_id,served_by)", StringComparison.Ordinal))
                {
                    // Value 0 must not create a table row.
                    return [Sample(0, ("domain", "idle"), ("result", "hit"), ("instance_id", "app-1"))];
                }

                return [];
            },
        };

        MetricsWindowStatsService sut = CreateSut(
            metrics: new MetricsStoreOptions
            {
                Enabled = true,
                BaseUrl = "http://localhost:9090",
            },
            client);

        WindowStatsDto result = await sut.GetAsync(
            "15m", null, null, cancellationToken: TestContext.Current.CancellationToken);

        result.Status.Should().Be(MetricsStoreStatusCodes.Connected);
        result.Domains.Should().BeEmpty();
        result.NoData.Should().BeTrue();
    }

    private static MetricsWindowStatsService CreateSut(
        MetricsStoreOptions metrics,
        ScriptedMetricsClient client,
        IReadOnlyList<AdminDomainConfigDto>? domains = null,
        TimeProvider? time = null)
    {
        AdminConsoleOptions opts = new()
        {
            Metrics = metrics,
            Instances =
            [
                new AdminInstanceOptions { Id = "app-1", Url = "http://app-1" },
            ],
        };
        IOptions<AdminConsoleOptions> options = Microsoft.Extensions.Options.Options.Create(opts);
        MetricsQueryService status = new(client, options, TimeProvider.System);
        HintEngine hints = TestHintEngine.Create(opts);
        FakeFanOutLocalClient local = new(domains ?? []);
        InstanceReachabilityCache reachability = new(options, TimeProvider.System);
        AdminFanOutService fanOut = new(local, options, reachability, TimeProvider.System);
        return new MetricsWindowStatsService(client, status, hints, fanOut, time ?? TimeProvider.System);
    }

    private static PrometheusInstantSample Sample(double value, params (string Key, string Value)[] labels) =>
        new()
        {
            Metric = labels.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal),
            Value = value,
        };

    private sealed class ScriptedMetricsClient : IMetricsQueryClient
    {
        public MetricsProbeResult Probe { get; set; } = new() { Succeeded = false, Error = "n/a" };
        public Func<string, IReadOnlyList<PrometheusInstantSample>> InstantHandler { get; set; } = _ => [];

        public Task<MetricsProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Probe);

        public Task<IReadOnlyList<PrometheusMatrixSeries>> QueryRangeAsync(
            string promQl,
            DateTimeOffset startUtc,
            DateTimeOffset endUtc,
            string step,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PrometheusMatrixSeries>>([]);

        public Task<IReadOnlyList<PrometheusInstantSample>> QueryInstantAsync(
            string promQl,
            DateTimeOffset? timeUtc = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(InstantHandler(promQl));
    }

    private sealed class FakeFanOutLocalClient(IReadOnlyList<AdminDomainConfigDto> domains) : IAdminApiClient
    {
        public Task<InstanceCallOutcome<AdminHealthDto>> GetHealthAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Ok(instance.Id, new AdminHealthDto
            {
                Healthy = true,
                InstanceId = instance.Id,
                UtcNow = DateTimeOffset.UtcNow,
                AdminEnabled = true,
            }));

        public Task<InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>>> GetDomainsAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Ok(instance.Id, domains));

        public Task<InstanceCallOutcome<CacheOrchestrator.Invalidation.CacheInvalidationResult>> InvalidateAsync(
            AdminInstanceOptions instance,
            AdminInvalidateRequest body,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<InstanceCallOutcome<AdminDomainMutationResultDto>> SetVersionAsync(
            AdminInstanceOptions instance,
            string domain,
            AdminVersionRequest body,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<InstanceCallOutcome<AdminDomainMutationResultDto>> PatchSettingsAsync(
            AdminInstanceOptions instance,
            string domain,
            AdminSettingsPatchRequest body,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<InstanceCallOutcome<AdminDomainSettingsCatalogDto>> GetDomainSettingsCatalogAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<InstanceCallOutcome<AdminApiClusterInfoDto>> GetClusterInfoAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Fail<AdminApiClusterInfoDto>(instance.Id, "no bus"));

        private static InstanceCallOutcome<T> Ok<T>(string id, T value) =>
            new()
            {
                InstanceId = id,
                Succeeded = true,
                Value = value,
                StatusCode = 200,
                LatencyMs = 1,
            };

        private static InstanceCallOutcome<T> Fail<T>(string id, string error) =>
            new()
            {
                InstanceId = id,
                Succeeded = false,
                Error = error,
                LatencyMs = 1,
            };
    }

    [Theory]
    [InlineData(true, "products", 0)]
    [InlineData(true, "pages", 4)]
    [InlineData(false, "products", 8)]
    public async Task FilteredWindow_DetectsHttpBeforeFiltering(bool http, string domain, int expected)
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = query =>
            {
                if (!query.Contains("sum by (domain,"))
                    return [];
                if (http && query.Contains("served_by") && !query.Contains("products"))
                    return [Sample(4, ("domain", "pages"), ("instance_id", "a"), ("result", "hit"))];
                if (query.Contains(MetricsPanelCatalog.DcRequests) && !query.Contains("pages"))
                    return [Sample(8, ("domain", "products"), ("instance_id", "a"), ("result", "hit"))];
                return [];
            }
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var window = await service.GetAsync("1h", null, null, domain, TestContext.Current.CancellationToken);
        Assert.Equal(expected, window.TotalRequests);
        if (domain == "products")
            Assert.Equal(8, Assert.Single(window.Domains).DataCache.Hits);
    }

    [Theory]
    [InlineData("domain,result,instance_id")]
    [InlineData("route,result,domain")]
    [InlineData("")]
    public async Task WindowFailure_PreventsFallback(string fragment)
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = q => q.Contains(fragment) ? throw new HttpRequestException("offline") : []
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var window = await service.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.Disconnected, window.Status);
        Assert.Contains("offline", window.Error);
        using var cancel = new CancellationTokenSource();
        client.InstantHandler = q =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetAsync("1h", null, null, cancellationToken: cancel.Token));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task WindowTotals_IncludeUnresolvedBeforeFilteringRows(bool hit, bool split)
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = q =>
            {
                if (!q.Contains("domain,result,instance_id,served_by"))
                    return [];
                var samples = new List<PrometheusInstantSample>
                {
                    Sample(1, ("domain", "_"), ("instance_id", "a"), ("result", "unresolved"))
                };
                if (hit)
                    samples.Add(Sample(1, ("domain", "pages"), ("instance_id", split ? "b" : "a"), ("result", "hit")));
                return samples;
            }
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var window = await service.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(window, System.Text.Json.JsonSerializerOptions.Web);
        var totals = json.GetProperty("instanceTotals").EnumerateArray().ToArray();
        Assert.Equal(split ? 2 : 1, totals.Length);
        Assert.Equal(hit ? 2L : 1L, window.TotalRequests);
        Assert.Equal(window.TotalRequests, totals.Sum(r => r.GetProperty("requests").GetInt64()));
        if (!split)
            Assert.Equal(window.OutputCacheHitShare, totals[0].GetProperty("pipeline").GetProperty("outputCacheHitShare").GetDouble());
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 20)]
    [InlineData(false, 20)]
    public async Task WindowRouteOwnership_UsesOnlyActiveResponses(bool reverse, int other)
    {
        const string route = "GET /{tenant}/items";
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = query =>
            {
                PrometheusInstantSample Row(string domain, int n) =>
                    Sample(n, ("domain", domain), ("route", route), ("result", "hit"), ("instance_id", "a"));
                if (query.Contains("route,result,domain)") && query.Contains(MetricsPanelCatalog.DcRequests))
                    return [Row("reads", 80)];
                if (!query.Contains("served_by") || query.Contains("route,result,instance_id"))
                    return [];
                var rows = new[] { Row("idle", other), Row("active", 60) };
                return reverse ? rows.Reverse().ToArray() : rows;
            }
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var window = await service.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        var endpoint = Assert.Single(window.Endpoints);
        Assert.Equal(60 + other, endpoint.Requests);
        Assert.Equal(other == 0 ? "active" : null, endpoint.ConfiguredDomain);
        Assert.Equal(other == 0 ? 1 : 0, window.Domains.Sum(d => d.Endpoints?.Count ?? 0));
    }

    [Fact]
    public async Task LegacyWindow_EstimatesBeforeCombiningInstances()
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = query =>
            {
                PrometheusInstantSample Row(string id, int n) =>
                    Sample(n, ("domain", "page"), ("route", "GET /"), ("result", "hit"), ("instance_id", id));
                if (query.Contains(MetricsPanelCatalog.DcRequests))
                    return [Row("a", 8)];
                return query.Contains(MetricsPanelCatalog.FactoryRuns) ? [Row("b", 2)] : [];
            }
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var window = await service.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(10, window.TotalRequests);
        Assert.Equal(10, Assert.Single(window.Domains).Requests);
        Assert.Equal(10, Assert.Single(window.Endpoints).Requests);
        Assert.Equal(10, Assert.Single(window.Domains).ByInstance!.Sum(x => x.Requests));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowLabels_KeepDistinctScrapeCasing(bool reverse)
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = query =>
            {
                if (!query.Contains("served_by"))
                    return [];
                PrometheusInstantSample Row(string id, int n) =>
                    Sample(n, ("domain", "catalog"), ("route", "GET /"), ("result", "hit"), ("instance_id", id));
                return reverse ? [Row("A", 5), Row("a", 2)] : [Row("a", 2), Row("A", 5)];
            }
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var window = await service.GetAsync("1h", null, null, cancellationToken: TestContext.Current.CancellationToken);
        var rows = Assert.Single(window.Domains).ByInstance!;
        Assert.Equal(2, rows.Single(r => r.InstanceId == "a").Requests);
        Assert.Equal(5, rows.Single(r => r.InstanceId == "A").Requests);
        Assert.Equal(2, Assert.Single(window.Endpoints).ByInstance!.Count);
        Assert.Equal(7, window.TotalRequests);
    }
}
