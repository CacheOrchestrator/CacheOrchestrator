using CacheOrchestrator.Admin;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Edge.Cloudflare;
using CacheOrchestrator.Edge.DependencyInjection;
using CacheOrchestrator.Edge.Invalidation;
using CacheOrchestrator.Edge.Tags;
using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Entity;
using CacheOrchestrator.Identity;
using CacheOrchestrator.IntegrationTests.Infrastructure;
using CacheOrchestrator.OutputCache;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;

namespace CacheOrchestrator.IntegrationTests.Edge;

public class CloudflareOutputCacheHttpTests
{
    [Fact]
    public async Task ClientSchedule_ControlsEdgeTtlAndRuntimeRescheduleRestoresConfiguredTtl()
    {
        DateTimeOffset now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var time = new MutableTimeProvider(now);
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "edge-schedule",
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:EdgeInstances:edge:Provider"] = "Cloudflare",
            ["Cache:EdgeInstances:edge:Cloudflare:ZoneId"] = "zone-1",
            ["Cache:EdgeInstances:edge:Cloudflare:ApiToken"] = "token-1",
            ["Cache:Domains:catalog:OutputCache:Enabled"] = "true",
            ["Cache:Domains:catalog:OutputCache:TtlSeconds"] = "3600",
            ["Cache:Domains:catalog:ClientCache:Cacheability"] = "Public",
            ["Cache:Domains:catalog:ClientCache:TtlSeconds"] = "3600",
            ["Cache:Domains:catalog:ClientCache:TtlMinSeconds"] = "60",
            ["Cache:Domains:catalog:ClientCache:ScheduledUpdateUtc"] = now.AddSeconds(700).ToString("O"),
            ["Cache:Domains:catalog:Edge:Enabled"] = "true",
            ["Cache:Domains:catalog:Edge:Instance"] = "edge",
            ["Cache:Domains:catalog:Edge:TtlSeconds"] = "600"
        });
        var queue = new RecordingEdgeInvalidationQueue();
        builder.Services.AddSingleton<TimeProvider>(time);
        builder.Services.AddSingleton<IEdgeInvalidationQueue>(queue);
        builder.Services.AddCacheOrchestrator(builder.Configuration);
        builder.Services.AddCacheOrchestratorEdge(
            builder.Configuration,
            edge => edge.AddCloudflare());

        await using WebApplication app = builder.Build();
        app.UseCacheOrchestrator();
        app.MapGet("/catalog", () => Results.Text("catalog"))
            .CacheOutputWithDomain("catalog");
        await app.StartAsync(TestContext.Current.CancellationToken);
        HttpClient client = app.GetTestClient();

        using HttpResponseMessage calm = await client.GetAsync("/catalog", TestContext.Current.CancellationToken);
        GetCloudflareMaxAge(calm).Should().Be(600);

        time.Advance(TimeSpan.FromSeconds(400));
        using HttpResponseMessage approaching = await client.GetAsync("/catalog", TestContext.Current.CancellationToken);
        GetCloudflareMaxAge(approaching).Should().Be(300);
        approaching.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=hit");

        time.Advance(TimeSpan.FromSeconds(400));
        using HttpResponseMessage hold = await client.GetAsync("/catalog", TestContext.Current.CancellationToken);
        GetCloudflareMaxAge(hold).Should().Be(60);

        DateTimeOffset nextUpdate = time.GetUtcNow().AddHours(1);
        await app.Services.GetRequiredService<ICacheOrchestratorManagement>().PatchSettingsAsync(
            "catalog",
            new AdminSettingsPatchRequest
            {
                Settings = new Dictionary<string, JsonElement>
                {
                    ["clientCache.scheduledUpdateUtc"] = JsonSerializer.SerializeToElement(nextUpdate.ToString("O"))
                }
            },
            TestContext.Current.CancellationToken);

        using HttpResponseMessage rescheduled = await client.GetAsync("/catalog", TestContext.Current.CancellationToken);
        GetCloudflareMaxAge(rescheduled).Should().Be(600);
        queue.Jobs.Should().BeEmpty();

        await app.Services.GetRequiredService<ICacheOrchestratorManagement>().PatchSettingsAsync(
            "catalog",
            new AdminSettingsPatchRequest
            {
                Settings = new Dictionary<string, JsonElement>
                {
                    ["clientCache.scheduledUpdateUtc"] = JsonSerializer.SerializeToElement(
                        time.GetUtcNow().AddSeconds(120).ToString("O"))
                },
                ApplyImmediately = true
            },
            TestContext.Current.CancellationToken);

        queue.Jobs.Should().ContainSingle();
    }

    [Fact]
    public async Task RuntimeVersionChange_QueuesPurgeOnlyForEdgeEnabledDomain()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "edge-test",
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:EdgeInstances:edge:Provider"] = "Cloudflare",
            ["Cache:EdgeInstances:edge:Cloudflare:ZoneId"] = "zone-1",
            ["Cache:EdgeInstances:edge:Cloudflare:ApiToken"] = "token-1",
            ["Cache:Domains:catalog:Edge:Enabled"] = "true",
            ["Cache:Domains:catalog:Edge:Instance"] = "edge",
            ["Cache:Domains:internal:Edge:Enabled"] = "false"
        });
        var queue = new RecordingEdgeInvalidationQueue();
        builder.Services.AddSingleton<IEdgeInvalidationQueue>(queue);
        builder.Services.AddCacheOrchestrator(builder.Configuration);
        builder.Services.AddCacheOrchestratorEdge(
            builder.Configuration,
            edge => edge.AddCloudflare());

        await using WebApplication app = builder.Build();
        await app.StartAsync(TestContext.Current.CancellationToken);
        ICacheOrchestratorManagement management = app.Services.GetRequiredService<ICacheOrchestratorManagement>();

        await management.SetVersionAsync(
            "catalog",
            new AdminVersionRequest { Version = "v2" },
            TestContext.Current.CancellationToken);
        await management.SetVersionAsync(
            "internal",
            new AdminVersionRequest { Version = "v2" },
            TestContext.Current.CancellationToken);

        queue.Jobs.Should().ContainSingle();
        EdgeInvalidationJob job = queue.Jobs.Single();
        job.InstanceName.Should().Be("edge");
        job.Tags.Should().Equal(
            new EdgeTagProjector().Project("edge-test-edge-edge", CacheTags.Domain("catalog")));
    }

    [Fact]
    public async Task ConfigurationReload_VersionAndDisable_QueueDomainPurges()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        var reload = new ReloadableMemoryConfigurationSource(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "edge-reload",
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:EdgeInstances:edge:Provider"] = "Cloudflare",
            ["Cache:EdgeInstances:edge:Cloudflare:ZoneId"] = "zone-1",
            ["Cache:EdgeInstances:edge:Cloudflare:ApiToken"] = "token-1",
            ["Cache:Domains:catalog:Version"] = "v1",
            ["Cache:Domains:catalog:Edge:Enabled"] = "true",
            ["Cache:Domains:catalog:Edge:Instance"] = "edge"
        });
        IConfigurationRoot configuration = new ConfigurationBuilder()
            .Add(reload)
            .Build();
        var queue = new RecordingEdgeInvalidationQueue();
        builder.Services.AddSingleton<IEdgeInvalidationQueue>(queue);
        builder.Services.AddCacheOrchestrator(configuration);
        builder.Services.AddCacheOrchestratorEdge(
            configuration,
            edge => edge.AddCloudflare());

        await using WebApplication app = builder.Build();
        await app.StartAsync(TestContext.Current.CancellationToken);
        queue.Jobs.Should().BeEmpty();

        reload.Provider!.SetAndReload("Cache:Domains:catalog:Version", "v2");
        await WaitForJobsAsync(queue, 1);
        reload.Provider.SetAndReload("Cache:Domains:catalog:VaryByHeaders:0", "X-Tenant");
        await WaitForJobsAsync(queue, 2);
        reload.Provider.SetAndReload("Cache:Domains:catalog:Edge:Enabled", "false");
        await WaitForJobsAsync(queue, 3);

        queue.Jobs.Should().HaveCount(3);
        queue.Jobs.Should().OnlyContain(job => job.Tags.Single() ==
            new EdgeTagProjector().Project("edge-reload-edge-edge", CacheTags.Domain("catalog")));
    }

    [Fact]
    public async Task ConfigurationReload_ScheduledUpdateChange_RecalculatesEdgeTtlWithoutPurge()
    {
        DateTimeOffset now = new(2030, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var reload = new ReloadableMemoryConfigurationSource(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "edge-schedule-reload",
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:EdgeInstances:edge:Provider"] = "Cloudflare",
            ["Cache:EdgeInstances:edge:Cloudflare:ZoneId"] = "zone-1",
            ["Cache:EdgeInstances:edge:Cloudflare:ApiToken"] = "token-1",
            ["Cache:Domains:catalog:ClientCache:TtlSeconds"] = "3600",
            ["Cache:Domains:catalog:ClientCache:TtlMinSeconds"] = "60",
            ["Cache:Domains:catalog:ClientCache:ScheduledUpdateUtc"] = "2030-01-01T00:00:00Z",
            ["Cache:Domains:catalog:Edge:Enabled"] = "true",
            ["Cache:Domains:catalog:Edge:Instance"] = "edge",
            ["Cache:Domains:catalog:Edge:TtlSeconds"] = "600"
        });
        IConfigurationRoot configuration = new ConfigurationBuilder().Add(reload).Build();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        var queue = new RecordingEdgeInvalidationQueue();
        builder.Services.AddSingleton<TimeProvider>(new MutableTimeProvider(now));
        builder.Services.AddSingleton<IEdgeInvalidationQueue>(queue);
        builder.Services.AddCacheOrchestrator(configuration);
        builder.Services.AddCacheOrchestratorEdge(configuration, edge => edge.AddCloudflare());

        await using WebApplication app = builder.Build();
        app.UseCacheOrchestrator();
        app.MapGet("/catalog", () => Results.Text("catalog"))
            .CacheOutputWithDomain("catalog");
        await app.StartAsync(TestContext.Current.CancellationToken);
        HttpClient client = app.GetTestClient();

        using HttpResponseMessage hold = await client.GetAsync("/catalog", TestContext.Current.CancellationToken);
        GetCloudflareMaxAge(hold).Should().Be(60);

        reload.Provider!.SetAndReload(
            "Cache:Domains:catalog:ClientCache:ScheduledUpdateUtc",
            "2030-02-01T00:00:00Z");

        using HttpResponseMessage rescheduled = await client.GetAsync("/catalog", TestContext.Current.CancellationToken);
        GetCloudflareMaxAge(rescheduled).Should().Be(600);
        queue.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task PurgeOnStartup_QueuesOnlyOptedInEdgeDomain()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "edge-startup",
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:EdgeInstances:edge:Provider"] = "Cloudflare",
            ["Cache:EdgeInstances:edge:Cloudflare:ZoneId"] = "zone-1",
            ["Cache:EdgeInstances:edge:Cloudflare:ApiToken"] = "token-1",
            ["Cache:Domains:catalog:Edge:Enabled"] = "true",
            ["Cache:Domains:catalog:Edge:Instance"] = "edge",
            ["Cache:Domains:catalog:Edge:PurgeOnStartup"] = "true",
            ["Cache:Domains:internal:Edge:Enabled"] = "false",
            ["Cache:Domains:internal:Edge:PurgeOnStartup"] = "true"
        });
        var queue = new RecordingEdgeInvalidationQueue();
        builder.Services.AddSingleton<IEdgeInvalidationQueue>(queue);
        builder.Services.AddCacheOrchestrator(builder.Configuration);
        builder.Services.AddCacheOrchestratorEdge(
            builder.Configuration,
            edge => edge.AddCloudflare());

        await using WebApplication app = builder.Build();
        await app.StartAsync(TestContext.Current.CancellationToken);
        await WaitForJobsAsync(queue, 1);

        queue.Jobs.Should().ContainSingle();
    }

    private static WebApplication BuildCatalogApp(bool strict = false, bool authenticated = false)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "edge-test",
            ["Cache:Domains:catalog:RequireAllAuthClaims"] = strict.ToString(),
            ["Cache:Domains:catalog:AuthBypassMode"] = "Never",
            ["Cache:Domains:catalog:VaryByAuthClaims:0"] = "sub",
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:EdgeInstances:edge:Provider"] = "Cloudflare",
            ["Cache:EdgeInstances:edge:Cloudflare:ZoneId"] = "zone-1",
            ["Cache:EdgeInstances:edge:Cloudflare:ApiToken"] = "token-1",
            ["Cache:Domains:catalog:OutputCache:Enabled"] = "true",
            ["Cache:Domains:catalog:OutputCache:TtlSeconds"] = "60",
            ["Cache:Domains:catalog:DataCache:Enabled"] = "true",
            ["Cache:Domains:catalog:DataCache:TtlSeconds"] = "60",
            ["Cache:Domains:catalog:ClientCache:Cacheability"] = "Public",
            ["Cache:Domains:catalog:Edge:Enabled"] = "true",
            ["Cache:Domains:catalog:Edge:Instance"] = "edge",
            ["Cache:Domains:catalog:Edge:TtlSeconds"] = "600"
        });
        builder.Services.AddCacheOrchestrator(builder.Configuration);
        builder.Services.AddCacheOrchestratorEdge(
            builder.Configuration,
            edge => edge.AddCloudflare());
        builder.Services.AddSingleton(new RequestCounter());
        WebApplication app = builder.Build();
        if (authenticated)
        {
            app.Use((HttpContext http, RequestDelegate next) =>
            {
                http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "alice")], "test"));
                return next(http);
            });
        }
        app.UseCacheOrchestrator();
        return app;
    }

    [Theory]
    [InlineData("GET", true, true)]
    [InlineData("HEAD", true, true)]
    [InlineData("GET", true, false)]
    [InlineData("POST", true, true)]
    [InlineData("POST", true, false)]
    [InlineData("GET", false, true)]
    [InlineData("POST", false, false)]
    public async Task UnboundMethod_EnforcesStrictPrivacyOnlyWhenEnabled(string method, bool strict, bool authenticated)
    {
        await using WebApplication app = BuildCatalogApp(strict, authenticated);
        var route = app.MapMethods("/unbound", ["GET", "HEAD", "POST"], (HttpContext http, RequestCounter calls) =>
        {
            calls.Increment();
            http.Response.OnStarting(() =>
            {
                http.Response.Headers.CacheControl = "public, max-age=60";
                return Task.CompletedTask;
            });
            return Results.Text("content");
        }).CacheOutputWithDomain("catalog");
        if (method != "POST")
            route.WithCacheIdentity(["POST"], CacheIdentities.Url);

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using HttpClient client = app.GetTestClient();
        for (int i = 0; i < 2; i++)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), "/unbound");
            using var response = await client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            response.Headers.CacheControl!.NoStore.Should().Be(strict);
            response.Headers.CacheControl.Public.Should().Be(!strict);
            response.Headers.Contains("Cache-Tag").Should().BeFalse();
            if (strict)
            {
                response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single().Should().Be("no-store");
                response.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=bypass");
            }
        }
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(2);
    }

    [Theory]
    [InlineData("private, no-store", "no-store", true)]
    [InlineData("No-Store", "no-store", false)]
    [InlineData("private, max-age=5", "private", true)]
    [InlineData("private", "private", false)]
    [InlineData("no-store", "no-store", false, true)]
    [InlineData("private", "private", false, true)]
    [InlineData("no-store", "no-store", true, true)]
    [InlineData("private", "private", true, true)]
    public async Task EndpointRestriction_PreventsSharedStorage(string directives, string expected, bool writeBody, bool late = false)
    {
        await using WebApplication app = BuildCatalogApp();
        app.MapGet("/restricted", (HttpContext http, RequestCounter calls) =>
        {
            calls.Increment();
            if (late)
            {
                http.Response.OnStarting(() =>
                {
                    http.Response.Headers.CacheControl = directives;
                    return Task.CompletedTask;
                });
            }
            else
            {
                http.Response.Headers.CacheControl = directives;
            }
            return writeBody ? Results.Text("content") : Results.Empty;
        }).CacheOutputWithDomain("catalog");
        await app.StartAsync(TestContext.Current.CancellationToken);
        using HttpClient client = app.GetTestClient();

        for (int i = 0; i < 2; i++)
        {
            using var response = await client.GetAsync("/restricted", TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            response.Headers.CacheControl!.Public.Should().BeFalse();
            if (expected == "private")
                response.Headers.CacheControl.Private.Should().BeTrue();
            else
                response.Headers.CacheControl.NoStore.Should().BeTrue();
            if (directives.Contains("max-age", StringComparison.Ordinal))
                response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(5));
            response.Headers.GetValues("X-CacheOrchestrator").Single().Should()
                .Contain("client=" + expected).And.Contain("oc=miss");
            response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single().Should().Be("no-store");
            response.Headers.Contains("Cache-Tag").Should().BeFalse();
        }
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(2);
    }

    [Fact]
    public async Task OutputCacheHit_ReplaysOriginalCloudflareTags()
    {
        await using WebApplication app = BuildCatalogApp();
        var calls = app.Services.GetRequiredService<RequestCounter>();
        app.MapGet("/products/{id:int}", async (
            HttpContext http,
            int id,
            IDomainDataCache cache,
            RequestCounter counter) =>
        {
            var value = await cache.GetOrSetEntityAsync(
                http,
                _ => Task.FromResult(
                    EntityCache.Create(new { id, call = counter.Increment() })
                        .DependsOn("categories", 7)),
                http.RequestAborted);
            return Results.Json(value);
        })
            .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "products");
        await app.StartAsync(TestContext.Current.CancellationToken);
        HttpClient client = app.GetTestClient();

        using HttpResponseMessage first = await client.GetAsync(
            "/products/42",
            TestContext.Current.CancellationToken);
        using HttpResponseMessage second = await client.GetAsync(
            "/products/42",
            TestContext.Current.CancellationToken);

        string firstTags = string.Join(',', first.Headers.GetValues("Cache-Tag"));
        string secondTags = string.Join(',', second.Headers.GetValues("Cache-Tag"));
        firstTags.Should().NotBeEmpty().And.Contain("coe1-");
        firstTags.Should().Contain(
            new EdgeTagProjector().Project("edge-test-edge-edge", "entity:catalog:categories:7"));
        secondTags.Should().Be(firstTags);
        first.Headers.Contains("X-CacheOrchestrator-Staged-Tags").Should().BeFalse();
        second.Headers.Contains("X-CacheOrchestrator-Staged-Tags").Should().BeFalse();
        second.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=hit");
        calls.Value.Should().Be(1);
    }

    private sealed class RequestCounter
    {
        private int _value;

        public int Value => _value;

        public int Increment() => Interlocked.Increment(ref _value);
    }

    private sealed class RecordingEdgeInvalidationQueue : IEdgeInvalidationQueue
    {
        public ConcurrentQueue<EdgeInvalidationJob> Jobs { get; } = new();

        public ValueTask EnqueueAsync(EdgeInvalidationJob job, CancellationToken cancellationToken)
        {
            Jobs.Enqueue(job);
            return ValueTask.CompletedTask;
        }
    }

    private static async Task WaitForJobsAsync(RecordingEdgeInvalidationQueue queue, int expected)
    {
        DateTimeOffset timeout = DateTimeOffset.UtcNow.AddSeconds(5);
        while (queue.Jobs.Count < expected && DateTimeOffset.UtcNow < timeout)
            await Task.Delay(25, TestContext.Current.CancellationToken);

        queue.Jobs.Count.Should().BeGreaterThanOrEqualTo(expected);
    }

    private static int GetCloudflareMaxAge(HttpResponseMessage response)
    {
        string header = response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single();
        string directive = header.Split(',', StringSplitOptions.TrimEntries)
            .Single(value => value.StartsWith("max-age=", StringComparison.Ordinal));
        return int.Parse(directive["max-age=".Length..], System.Globalization.CultureInfo.InvariantCulture);
    }
}
