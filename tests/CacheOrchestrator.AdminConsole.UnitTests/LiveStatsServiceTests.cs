using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.AdminConsole.Services;
using CacheOrchestrator.AdminConsole.Services.Hints;
using CacheOrchestrator.AdminConsole.Services.Metrics;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.AdminConsole.UnitTests;

public class LiveStatsServiceTests
{
    [Fact]
    public async Task GetAsync_NotConfigured_ReturnsHealthWithoutRates()
    {
        LiveStatsService sut = CreateSut(
            new MetricsStoreOptions { Enabled = false },
            new ScriptedMetricsClient());

        LiveSnapshotDto snap = await sut.GetAsync(TestContext.Current.CancellationToken);

        snap.Status.Should().Be(MetricsStoreStatusCodes.NotConfigured);
        snap.Instances.Should().ContainSingle(i => i.Id == "app-1");
        snap.Domains.Should().BeEmpty();
        snap.Endpoints.Should().BeEmpty();
        snap.HintSummary.Critical.Should().Be(0);
    }

    [Fact]
    public async Task GetAsync_Connected_MapsClusterAndEntityRates()
    {
        ScriptedMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            InstantHandler = promQl =>
            {
                if (promQl.Contains("served_by", StringComparison.Ordinal))
                    return [Sample(12.5, ("route", "GET /api/catalog"), ("domain", "catalog"), ("result", "hit"), ("served_by", "oc"))];

                if (promQl.Contains("sum by (instance_id)", StringComparison.Ordinal))
                {
                    return [Sample(12.5, ("instance_id", "app-1"))];
                }

                return [];
            },
        };

        LiveStatsService sut = CreateSut(
            new MetricsStoreOptions
            {
                Enabled = true,
                BaseUrl = "http://localhost:9090",
            },
            client,
            domains:
            [
                new AdminDomainConfigDto
                {
                    Name = "catalog",
                    Version = "1",
                    DataCacheInstanceName = "default",
                },
                new AdminDomainConfigDto
                {
                    Name = "quiet",
                    Version = "1",
                    DataCacheInstanceName = "default",
                },
            ]);

        LiveSnapshotDto snap = await sut.GetAsync(TestContext.Current.CancellationToken);

        snap.Status.Should().Be(MetricsStoreStatusCodes.Connected);
        snap.Lookback.Should().Be(LiveStatsService.DefaultLookback);
        snap.Cluster.RequestRate.Should().BeApproximately(12.5, 0.001);
        snap.Pipeline.Should().NotBeNull();
        snap.Domains.Should().ContainSingle(d => d.Name == "catalog");
        snap.Domains.Single(d => d.Name == "catalog").PeakRequestRate.Should().BeApproximately(12.5, 0.001);
        snap.Endpoints.Should().ContainSingle(e => e.Route == "GET /api/catalog");
        snap.QuietDomains.Should().ContainSingle(d => d.Name == "quiet" && d.Requests == 0);
        // Lightweight hints from live rates (may be empty when shares are healthy).
        snap.HintSummary.Should().NotBeNull();
    }

    [Fact]
    public async Task GetAsync_HighFactoryShare_EmitsHintWarningOrCritical()
    {
        ScriptedMetricsClient client = new()
        {
            Probe = new MetricsProbeResult { Succeeded = true, LatencyMs = 1 },
            InstantHandler = promQl =>
            {
                if (promQl.Contains("served_by", StringComparison.Ordinal))
                    return [Sample(10, ("domain", "hot"), ("result", "miss"), ("served_by", "factory"))];
                if (promQl.Contains(MetricsPanelCatalog.FactoryRuns, StringComparison.Ordinal))
                    return [Sample(20, ("domain", "hot"), ("result", "miss"))];

                return [];
            },
        };

        LiveStatsService sut = CreateSut(
            new MetricsStoreOptions { Enabled = true, BaseUrl = "http://localhost:9090" },
            client,
            domains:
            [
                new AdminDomainConfigDto
                {
                    Name = "hot",
                    Version = "1",
                    DataCacheInstanceName = "default",
                },
            ]);

        LiveSnapshotDto snap = await sut.GetAsync(TestContext.Current.CancellationToken);
        snap.Status.Should().Be(MetricsStoreStatusCodes.Connected);
        snap.Domains.Should().ContainSingle(d => d.Name == "hot");
        Assert.Equal(20, snap.Cluster.FactoryRate);
        Assert.Equal(1, snap.Cluster.FactoryShare);
        Assert.Equal(600, snap.Domains.Single().Requests);
        Assert.Equal(1200, snap.Domains.Single().DataCache.FactoryRuns);
        Assert.Equal(1, snap.Domains.Single().Pipeline.FactoryShare);
        (snap.HintSummary.Warning + snap.HintSummary.Critical).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task FractionalRates_ComputeSharesBeforeRoundingAcrossRoutes()
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = query =>
            {
                PrometheusInstantSample Row(string route, double rate, string result, string source) =>
                    Sample(rate / 60, ("domain", "catalog"), ("route", route), ("result", result), ("served_by", source));
                return query.Contains("served_by")
                    ? [Row("GET /a", 1.4, "hit", "oc"), Row("GET /a", 1.6, "miss", "factory"),
                       Row("GET /b", 0.4, "off", "stale"), Row("GET /b", 0.6, "off", "dc")]
                    : [];
            }
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var live = await service.GetAsync(TestContext.Current.CancellationToken);
        var domain = Assert.Single(live.Domains);
        Assert.Equal(4, domain.Requests);
        Assert.Equal(.35, live.Cluster.OutputCacheHitShare!.Value, 10);
        Assert.Equal(.5, live.Cluster.FactoryShare!.Value, 10);
        Assert.Equal(.1, live.Cluster.FactoryFailShare!.Value, 10);
        Assert.Equal(.15, live.Pipeline!.DataCacheHitShare!.Value, 10);
        Assert.Equal(.5, domain.DataCache.FactoryShare!.Value, 10);
        Assert.Equal(.1, domain.Pipeline.StaleShare!.Value, 10);
        Assert.Equal(1.6 / 3, live.Endpoints.Single(e => e.Route == "GET /a").Pipeline.FactoryShare!.Value, 10);
    }

    [Fact]
    public async Task UnresolvedOutcomes_ContributeToRequestRateAndOtherShare()
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = q => q.Contains("served_by")
                ? [Sample(1, ("domain", "catalog"), ("result", "hit"), ("served_by", "oc")),
                   Sample(1, ("domain", "_"), ("result", "unresolved"), ("served_by", "other"))]
                : []
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var live = await service.GetAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, live.Cluster.RequestRate);
        Assert.Equal(.5, live.Cluster.OutputCacheHitShare);
        Assert.Equal(.5, live.Pipeline!.OtherShare);
        Assert.Null(live.Cluster.FactoryRate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptySeries_DistinguishMissingFromMeasuredZero(bool measured)
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = _ => measured ? [Sample(0)] : []
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var live = await service.GetAsync(TestContext.Current.CancellationToken);
        Assert.Equal(measured ? 0d : (double?)null, live.Cluster.RequestRate);
        Assert.Equal(measured ? 0d : (double?)null, live.Cluster.FactoryRate);
        Assert.Null(live.Cluster.FactoryShare);
    }

    private static LiveStatsService CreateSut(
        MetricsStoreOptions metrics,
        ScriptedMetricsClient client,
        IReadOnlyList<AdminDomainConfigDto>? domains = null,
        Dictionary<string, string>? aliases = null)
    {
        AdminConsoleOptions opts = new()
        {
            Metrics = metrics,
            Instances = (aliases?.Keys.AsEnumerable() ?? ["app-1"])
                .Select(id => new AdminInstanceOptions { Id = id, Url = "http://" + id }).ToList(),
        };
        IOptions<AdminConsoleOptions> options = Microsoft.Extensions.Options.Options.Create(opts);
        MetricsQueryService metricsSvc = new(client, options, TimeProvider.System);
        FakeLocal local = new(domains ?? [], aliases);
        InstanceReachabilityCache reachability = new(options, TimeProvider.System);
        AdminFanOutService fanOut = new(local, options, reachability, TimeProvider.System);
        HintEngine hints = TestHintEngine.Create(opts);
        return new LiveStatsService(client, metricsSvc, fanOut, hints, TimeProvider.System);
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

    private sealed class FakeLocal(IReadOnlyList<AdminDomainConfigDto> domains, Dictionary<string, string>? aliases) : IAdminApiClient
    {
        public Task<InstanceCallOutcome<AdminHealthDto>> GetHealthAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new InstanceCallOutcome<AdminHealthDto>
            {
                InstanceId = instance.Id,
                Succeeded = true,
                StatusCode = 200,
                LatencyMs = 1,
                Value = new AdminHealthDto
                {
                    Healthy = true,
                    InstanceId = aliases?.GetValueOrDefault(instance.Id) ?? instance.Id,
                    UtcNow = DateTimeOffset.UtcNow,
                    AdminEnabled = true,
                },
            });

        public Task<InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>>> GetDomainsAsync(
            AdminInstanceOptions instance,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>>
            {
                InstanceId = instance.Id,
                Succeeded = true,
                StatusCode = 200,
                LatencyMs = 1,
                Value = domains,
            });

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
            Task.FromResult(new InstanceCallOutcome<AdminApiClusterInfoDto>
            {
                InstanceId = instance.Id,
                Succeeded = false,
                Error = "no bus",
                LatencyMs = 1,
            });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RouteOwnership_UsesOnlyActiveResponses(bool reverse, bool shared)
    {
        const string route = "GET /{tenant}/items";
        var rows = new[]
        {
            Sample(shared ? 1 : 0, ("domain", "other"), ("route", route), ("result", "hit"), ("served_by", "oc")),
            Sample(1, ("domain", "active"), ("route", route), ("result", "miss"))
        };
        if (reverse)
            Array.Reverse(rows);
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = q => q.Contains("served_by") ? rows :
                q.Contains(MetricsPanelCatalog.FactoryRuns) ? [Sample(1, ("domain", "active"), ("route", route))] : []
        };
        var snapshot = await CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client)
            .GetAsync(TestContext.Current.CancellationToken);
        var endpoint = Assert.Single(snapshot.Endpoints);
        Assert.Equal(shared ? 120 : 60, endpoint.Requests);
        Assert.Equal(shared ? null : "active", endpoint.ConfiguredDomain);
        if (!shared)
            Assert.Equal(1, snapshot.Cluster.FactoryShare);
    }

    [Fact]
    public async Task LiveFailure_IsNotAnEmptyMeasurement()
    {
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = q => q.Contains("served_by") ? throw new HttpRequestException("offline") : []
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client);
        var snapshot = await service.GetAsync(TestContext.Current.CancellationToken);
        Assert.Equal(MetricsStoreStatusCodes.Disconnected, snapshot.Status);
        using var cancel = new CancellationTokenSource();
        client.InstantHandler = q =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetAsync(cancel.Token));
    }

    [Theory]
    [InlineData("a", "b", "b", "c")]
    [InlineData("b", "c", "b", "c")]
    [InlineData("A", "B", "A", "B")]
    [InlineData("x", "X", "x", "X")]
    [InlineData("b", null, "b", "c")]
    [InlineData("a", "b", "b", "a")]
    public async Task LiveLabels_AssignEachSeriesOnce(string first, string? second, string reportedA, string reportedB)
    {
        foreach (bool reverse in new[] { false, true })
        {
            Dictionary<string, string> aliases = new() { ["a"] = reportedA, ["b"] = reportedB };
            if (reverse)
                aliases = aliases.Reverse().ToDictionary();
            var samples = new List<PrometheusInstantSample> { Sample(2, ("instance_id", first)) };
            if (second is not null)
                samples.Add(Sample(5, ("instance_id", second)));
            if (reverse)
                samples.Reverse();
            var client = new ScriptedMetricsClient
            {
                Probe = new() { Succeeded = true },
                InstantHandler = q => q.Contains("instance_id") ? samples
                    : q.Contains("served_by") ? [Sample(second is null ? 2 : 7, ("result", "hit"))] : []
            };
            var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client, aliases: aliases);
            var live = await service.GetAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, live.Instances.Count);
            if (second is null || reportedB == "a")
            {
                Assert.All(live.Instances, i => Assert.Null(i.Requests));
                var json = System.Text.Json.JsonSerializer.SerializeToElement(live.Instances, System.Text.Json.JsonSerializerOptions.Web);
                Assert.All(json.EnumerateArray(), i => Assert.True(i.GetProperty("metricsAmbiguous").GetBoolean()));
                continue;
            }
            Assert.Equal(120, live.Instances.Single(i => i.Id == "a").Requests);
            Assert.Equal(300, live.Instances.Single(i => i.Id == "b").Requests);
            Assert.Equal(7, live.Cluster.RequestRate);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedSchemes_FlagUnassignedSharedTraffic(bool reverse)
    {
        Dictionary<string, string> aliases = new() { ["a"] = "b", ["b"] = "c" };
        var samples = new List<PrometheusInstantSample>
        {
            Sample(2, ("instance_id", "a")), Sample(5, ("instance_id", "b")), Sample(3, ("instance_id", "c"))
        };
        if (reverse)
        {
            samples.Reverse();
            aliases = aliases.Reverse().ToDictionary();
        }
        var client = new ScriptedMetricsClient
        {
            Probe = new() { Succeeded = true },
            InstantHandler = q => q.Contains("instance_id") ? samples
                : q.Contains("served_by") ? [Sample(10, ("result", "hit"))] : []
        };
        var service = CreateSut(new() { Enabled = true, BaseUrl = "http://localhost:9090" }, client, aliases: aliases);
        var live = await service.GetAsync(TestContext.Current.CancellationToken);
        Assert.Equal(10, live.Cluster.RequestRate);
        Assert.Equal(120, live.Instances.Single(i => i.Id == "a").Requests);
        Assert.Equal(180, live.Instances.Single(i => i.Id == "b").Requests);
        Assert.All(live.Instances, i => Assert.True(i.MetricsAmbiguous));
    }
}
