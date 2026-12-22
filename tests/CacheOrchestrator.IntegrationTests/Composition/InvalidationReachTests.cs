using CacheOrchestrator.Admin;
using CacheOrchestrator.Cluster;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.IntegrationTests.Infrastructure;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.Redis;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Text.Json;

namespace CacheOrchestrator.IntegrationTests.Composition;

[Collection("Redis")]
public sealed class InvalidationReachTests(RedisFixture redis)
{
    [Theory]
    // data provider, output provider, output enabled, bus peers (true = applied), expected
    [InlineData("InMemory", "InMemory", true, null, CacheInvalidationReach.LocalOnly)]
    [InlineData("Redis", "Redis", true, null, CacheInvalidationReach.Distributed)]
    [InlineData("Redis", "InMemory", true, null, CacheInvalidationReach.Degraded)]
    [InlineData("InMemory", "Redis", true, null, CacheInvalidationReach.Degraded)]
    [InlineData("Redis", "InMemory", false, null, CacheInvalidationReach.Distributed)]
    [InlineData("InMemory", "InMemory", true, new[] { true, true }, CacheInvalidationReach.Distributed)]
    [InlineData("InMemory", "InMemory", true, new[] { true, false }, CacheInvalidationReach.Degraded)]
    [InlineData("InMemory", "InMemory", true, new bool[0], CacheInvalidationReach.LocalOnly)]
    public async Task Result_tells_which_instances_were_covered(
        string dataProvider, string outputProvider, bool outputEnabled, bool[]? peers, CacheInvalidationReach expected)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var warnings = new WarningLog();
        await using WebApplication app = Build(dataProvider, outputProvider, outputEnabled, warnings,
            services =>
            {
                if (peers is not null)
                    services.AddSingleton<IClusterCommandBus>(new StubBus(peers));
            });
        await app.StartAsync(cancellationToken);
        var invalidator = app.Services.GetRequiredService<ICacheOrchestratorInvalidator>();

        CacheInvalidationResult result = await invalidator.InvalidateEntityAsync("catalog", "products", "1", cancellationToken);
        result.Reach.Should().Be(expected);
        result.Succeeded.Should().BeTrue("the meaning of Succeeded did not change");
        (await invalidator.InvalidateDomainsAsync(["catalog"], cancellationToken)).Reach.Should().Be(expected);

        bool gap = (dataProvider, outputProvider, outputEnabled, peers) is ("Redis", "InMemory", true, null);
        warnings.Messages.Where(m => m.Contains("private to each application instance")).Should().HaveCount(gap ? 1 : 0);
    }

    [Fact]
    public async Task Admin_api_reports_reach_as_text_with_host_json_defaults()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using WebApplication app = Build("Redis", "InMemory", true, new WarningLog(), _ => { });
        app.MapCacheOrchestratorAdmin();
        await app.StartAsync(cancellationToken);
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync("/cache-admin/local/invalidate",
            new AdminInvalidateRequest { Scope = "domain", Domain = "catalog" }, cancellationToken);
        response.EnsureSuccessStatusCode();
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);

        body.GetProperty("reach").GetString().Should().Be("Degraded");
        body.Deserialize<CacheInvalidationResult>(JsonSerializerOptions.Web)!.Reach.Should().Be(CacheInvalidationReach.Degraded);
    }

    private WebApplication Build(string dataProvider, string outputProvider, bool outputEnabled, WarningLog warnings,
        Action<IServiceCollection> configure)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.Sources.Clear(); // A referenced sample copies its appsettings.json to the test output.
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(warnings);
        builder.Configuration["Cache:Namespace"] = "reach-" + Guid.NewGuid().ToString("N");
        builder.Configuration["Cache:Redis:Configuration"] = redis.ConnectionString;
        builder.Configuration["Cache:OutputCache:Provider"] = outputProvider;
        builder.Configuration["Cache:DataCacheInstances:default:Provider"] = dataProvider;
        builder.Configuration["Cache:Domains:catalog:OutputCache:Enabled"] = outputEnabled.ToString();
        builder.Configuration["Cache:Admin:Enabled"] = "true";
        builder.Configuration["Cache:Admin:AllowUnauthenticated"] = "true";
        builder.Services.AddCacheOrchestrator(builder.Configuration, o => o.AddRedisBackend());
        configure(builder.Services);
        return builder.Build();
    }

    private sealed class StubBus(bool[] peers) : IClusterCommandBus
    {
        public bool IsEnabled => true;

        public Task<ClusterPublishResult> PublishAsync(ClusterCommand command, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ClusterPublishResult([.. peers.Select((ok, index) =>
                new ClusterPeerPublishOutcome { PeerId = "peer-" + index, Succeeded = ok, Error = ok ? null : "down" })]));
    }

    private sealed class WarningLog : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                lock (Messages)
                    Messages.Add(formatter(state, exception));
            }
        }
    }
}
