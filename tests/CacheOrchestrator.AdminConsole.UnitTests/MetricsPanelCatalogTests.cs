using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Services.Metrics;

namespace CacheOrchestrator.AdminConsole.UnitTests;

public class MetricsPanelCatalogTests
{
    [Fact]
    public void BuildPromQl_request_rate_includes_metric_name()
    {
        string q = MetricsPanelCatalog.BuildPromQl("request_rate", domains: null);
        Assert.Contains(MetricsPanelCatalog.OcRequests, q, StringComparison.Ordinal);
        Assert.Contains("rate(", q, StringComparison.Ordinal);
        Assert.Contains("sum by (domain)", q, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPromQl_domain_filter_preserves_alternatives()
    {
        string q = MetricsPanelCatalog.BuildPromQl("oc_hit_share", ["catalog", "other"]);
        Assert.Contains("domain=~\"catalog|other\"", q, StringComparison.Ordinal);
        Assert.Contains("result=\"hit\"", q, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPromQl_route_and_instance_filters()
    {
        string q = MetricsPanelCatalog.BuildPromQl(
            "request_rate",
            domains: null,
            instanceIds: ["app-1"],
            routes: ["GET /api/catalog"]);
        Assert.Contains("instance_id=~\"app-1\"", q, StringComparison.Ordinal);
        Assert.Contains("route=~\"GET /api/catalog\"", q, StringComparison.Ordinal);
        Assert.Contains("sum by (route)", q, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPromQl_unknown_panel_throws()
    {
        Assert.Throws<ArgumentException>(() => MetricsPanelCatalog.BuildPromQl("nope", null));
    }

    [Fact]
    public void BuildWindowCountPromQl_UsesLastOverTimeDelta_NotBareIncrease()
    {
        // Bare increase() under-counts the first sample and can return 0 that blocks PromQL `or`,
        // so a new series appears once then vanishes on the next scrape (Console table bug).
        string q = MetricsPanelCatalog.BuildWindowCountPromQl(
            "domain,result",
            MetricsPanelCatalog.OcRequests,
            "900s");

        Assert.Contains("last_over_time(", q, StringComparison.Ordinal);
        Assert.Contains("offset 900s", q, StringComparison.Ordinal);
        Assert.Contains("and (resets(", q, StringComparison.Ordinal);
        Assert.Contains("or last_over_time(", q, StringComparison.Ordinal);
        Assert.DoesNotContain("round(", MetricsPanelCatalog.BuildWindowCountPromQl(
            "domain", MetricsPanelCatalog.FactoryDurationSum, "900s"));
    }

    [Fact]
    public void BuildPromQl_factory_panels()
    {
        string p95 = MetricsPanelCatalog.BuildPromQl("factory_p95_ms", ["catalog"]);
        Assert.Contains(MetricsPanelCatalog.FactoryDurationBucket, p95, StringComparison.Ordinal);
        Assert.Contains("histogram_quantile(0.95", p95, StringComparison.Ordinal);

        string rate = MetricsPanelCatalog.BuildPromQl("factory_run_rate", null);
        Assert.Contains(MetricsPanelCatalog.FactoryRuns, rate, StringComparison.Ordinal);
        Assert.DoesNotContain(MetricsPanelCatalog.DcRequests, rate, StringComparison.Ordinal);

        string share = MetricsPanelCatalog.BuildPromQl("factory_share", null);
        Assert.Contains(MetricsPanelCatalog.OcRequests, share, StringComparison.Ordinal);
        Assert.Contains("served_by=~", share, StringComparison.Ordinal);

        string stale = MetricsPanelCatalog.BuildPromQl("dc_stale_share", null);
        Assert.DoesNotContain(MetricsPanelCatalog.DcRequests, stale, StringComparison.Ordinal);
        Assert.Contains(MetricsPanelCatalog.OcRequests, stale, StringComparison.Ordinal);
        Assert.Contains("served_by=\"stale\"", stale, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeLabelValue_strips_injection_chars()
    {
        Assert.Equal("products_v1", MetricsPanelCatalog.SanitizeLabelValue("products_v1"));
        Assert.Equal("ab", MetricsPanelCatalog.SanitizeLabelValue("a b;()"));
    }

    [Theory]
    [InlineData("1h", "1h")]
    [InlineData("24H", "24h")]
    [InlineData("nope", "1h")]
    [InlineData(null, "1h")]
    public void MetricsRange_Normalize(string? input, string expected)
    {
        Assert.Equal(expected, MetricsRange.Normalize(input));
    }

    [Fact]
    public void CombinePath_prefixes_api()
    {
        Assert.Equal("/api/v1/query", PrometheusMetricsQueryClient.CombinePath(null, "/api/v1/query"));
        Assert.Equal("/prometheus/api/v1/query", PrometheusMetricsQueryClient.CombinePath("/prometheus", "/api/v1/query"));
        Assert.Equal("/prometheus/api/v1/query", PrometheusMetricsQueryClient.CombinePath("prometheus/", "/api/v1/query"));
    }

    [Fact]
    public void LiteralSelectors_PreserveNamesAndEscapeBothGrammars()
    {
        string query = MetricsPanelCatalog.BuildPromQl("request_rate", ["tenant@1", "tenant:1"],
            ["app.1"], ["GET /foo/{id:int?}"]);
        Assert.Contains("tenant@1|tenant:1", query);
        Assert.Contains(@"app\\.1", query);
        Assert.Contains(@"GET /foo/\\{id:int\\?\\}", query);
        Assert.Throws<ArgumentException>(() => MetricsPanelCatalog.BuildPromQl("request_rate", ["bad;drop"]));
    }

    [Theory]
    [InlineData("5m")]
    [InlineData("900s")]
    public void WindowCounter_UsesTheExpressionExercisedByPromtool(string duration)
    {
        using var stream = typeof(MetricsPanelCatalogTests).Assembly.GetManifestResourceStream("WindowCounters.yml");
        using var reader = new StreamReader(stream!);
        string expression = MetricsPanelCatalog.BuildWindowCountPromQl("domain", "events_total", duration);
        Assert.Contains($"expr: '{expression}'", reader.ReadToEnd());
    }
}
