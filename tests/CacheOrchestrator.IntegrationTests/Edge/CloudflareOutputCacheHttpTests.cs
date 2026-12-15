using CacheOrchestrator.Admin;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Edge.Cloudflare;
using CacheOrchestrator.Edge.DependencyInjection;
using CacheOrchestrator.Edge.Invalidation;
using CacheOrchestrator.Edge.Tags;
using CacheOrchestrator.Edge.Varnish;
using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Entity;
using CacheOrchestrator.Identity;
using CacheOrchestrator.Invalidation;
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
using System.Net.Http.Json;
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
            ["Cache:EmitDiagnosticsHeaders"] = "true",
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
        approaching.Headers.Date.Should().Be(time.GetUtcNow());
        approaching.Headers.Age.Should().BeNull();
        approaching.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=hit");

        time.Advance(TimeSpan.FromSeconds(400));
        using HttpResponseMessage hold = await client.GetAsync("/catalog", TestContext.Current.CancellationToken);
        GetCloudflareMaxAge(hold).Should().Be(60);
        hold.Headers.Date.Should().Be(time.GetUtcNow());
        hold.Headers.Age.Should().BeNull();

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

    [Theory]
    [InlineData(30, 30, 1)]
    [InlineData(120, 60, 0)]
    [InlineData(0, 600, 0)]
    public async Task ImmediateTtlPatch_PurgesEdgeOnlyWhenImplicitScheduleFloorShortensFreshness(
        int ttl, int expectedEdgeTtl, int purges)
    {
        var queue = new RecordingEdgeInvalidationQueue();
        await using var app = BuildCatalogApp(queue: queue, configure: config =>
            config["Cache:Domains:catalog:ClientCache:ScheduledUpdateUtc"] = "2000-01-01T00:00:00Z");
        app.MapGet("/catalog", () => "catalog").CacheOutputWithDomain("catalog");
        var cancellationToken = TestContext.Current.CancellationToken;
        await app.StartAsync(cancellationToken);
        using var client = app.GetTestClient();
        using var initial = await client.GetAsync("/catalog", cancellationToken);
        GetCloudflareMaxAge(initial).Should().Be(60);

        await app.Services.GetRequiredService<ICacheOrchestratorManagement>().PatchSettingsAsync(
            "catalog",
            new AdminSettingsPatchRequest
            {
                Settings = new Dictionary<string, JsonElement>
                {
                    ["clientCache.ttlSeconds"] = JsonSerializer.SerializeToElement(ttl)
                },
                ApplyImmediately = true
            },
            cancellationToken);

        using var updated = await client.GetAsync("/catalog", cancellationToken);
        GetCloudflareMaxAge(updated).Should().Be(expectedEdgeTtl);
        queue.Jobs.Should().HaveCount(purges);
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
            ["Cache:EmitDiagnosticsHeaders"] = "true",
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingRevision_LeavesExplicitClientAndEdgePolicyIntact(bool output)
    {
        await using var app = BuildCatalogApp(revision: true, configure: config =>
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString());
        app.MapGet("/row", () => "ok").CacheOutputWithDomain("catalog").WithCacheIdentity(["GET"], "row");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/row", token);
        Assert.Contains(output ? "oc=bypass" : "oc=off", response.Headers.GetValues("X-CacheOrchestrator").Single());
        Assert.True(response.Headers.CacheControl?.Public);
        Assert.Equal(600, GetCloudflareMaxAge(response));
    }

    private sealed class DraftContract : ICacheIdentityContract
    {
        public string Name => "draft";
        public ValueTask<CacheIdentityMaterial?> BuildAsync(CacheIdentityContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(context.HttpContext.Request.Headers.ContainsKey("X-Draft")
                ? null : CacheIdentityMaterial.Empty);
    }

    [Theory]
    [InlineData(true, false, "cookie")]
    [InlineData(false, true, "cookie")]
    [InlineData(false, false, "header")]
    [InlineData(true, true, "header")]
    [InlineData(true, true, "contract")]
    [InlineData(false, false, "contract")]
    [InlineData(false, true, "client-only")]
    public async Task ServerOnlyVariants_BlockExternalReuse(bool output, bool varnish, string mode)
    {
        bool named = mode is "contract" or "client-only";
        await using var app = BuildCatalogApp(configure: config =>
        {
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
            if (mode == "cookie")
                config["Cache:Domains:catalog:VaryByCookies:0"] = "theme";
            if (mode == "header")
                config["Cache:Domains:catalog:VaryByHeaders:0"] = "X-Api-Key";
            if (varnish)
            {
                config["Cache:EdgeInstances:edge:Provider"] = "Varnish";
                config["Cache:EdgeInstances:edge:Varnish:PurgeUrl"] = "http://localhost/purge";
                config["Cache:EdgeInstances:edge:Varnish:ApiKey"] = "test";
            }
        }, contract: new DraftContract());
        int calls = 0;
        string header = named ? "X-Draft" : mode == "header" ? "X-Api-Key" : "Cookie";
        var route = app.MapGet("/theme", async (HttpContext http, IDomainDataCache cache) =>
        {
            string Read() => $"{http.Request.Headers[header]}-{++calls}";
            return mode == "client-only" ? Read() :
                await cache.GetOrSetAsync(http, _ => Task.FromResult(Read()), http.RequestAborted);
        }).CacheOutputWithDomain("catalog");
        if (named)
            route.WithCacheIdentity(["GET"], "draft");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        async Task Check(string? value, int expected, string status)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/theme");
            if (value is not null)
                request.Headers.Add(header, value);
            using var response = await client.SendAsync(request, token);
            Assert.Equal($"{value}-{expected}", await response.Content.ReadAsStringAsync(token));
            Assert.Contains("oc=" + (output ? status : "off"), response.Headers.GetValues("X-CacheOrchestrator").Single());
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.False(response.Headers.Contains(varnish ? "xkey" : "Cache-Tag"));
            Assert.Equal(varnish ? "0" : "no-store", response.Headers.GetValues(
                varnish ? "X-CacheOrchestrator-Edge-Cacheable" : "Cloudflare-CDN-Cache-Control").Single());
        }
        await Check(null, 1, "miss");
        await Check("theme=dark", 2, named ? "bypass" : "miss");
        await Check("theme=light", 3, named ? "bypass" : "miss");
        await Check("theme=dark", named ? 4 : 2, named ? "bypass" : "hit");
        await Check(null, mode == "client-only" ? 5 : 1, "hit");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task SensitiveHeader_PreservesBoundariesAndOrder(bool output, bool splitFirst)
    {
        await using var app = BuildCatalogApp(configure: config =>
        {
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
            config["Cache:Domains:catalog:VaryByHeaders:0"] = "X-Api-Key";
        });
        int calls = 0;
        app.MapGet("/appearance", (HttpContext http, IDomainDataCache cache) =>
            cache.GetOrSetAsync(http, _ => Task.FromResult(
                string.Join("|", http.Request.Headers["X-Api-Key"].ToArray()) + "-" + ++calls), http.RequestAborted))
            .CacheOutputWithDomain("catalog");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        string[][] variants = [["dark", "light"], ["dark,light"], ["light", "dark"], ["dark", "", "light"]];
        if (!splitFirst)
            (variants[0], variants[1]) = (variants[1], variants[0]);
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < variants.Length; i++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/appearance");
                request.Headers.Add("X-Api-Key", variants[i]);
                using var response = await client.SendAsync(request, token);
                Assert.Equal(string.Join("|", variants[i]) + "-" + (i + 1), await response.Content.ReadAsStringAsync(token));
                string diag = response.Headers.GetValues("X-CacheOrchestrator").Single();
                Assert.Contains((output ? "oc=" : "dc=") + (pass == 0 ? "miss" : "hit"), diag);
                Assert.True(response.Headers.CacheControl?.NoStore);
                Assert.Equal("no-store", response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single());
            }
        }
        Assert.Equal(variants.Length, calls);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ConfigurationReload_VersionAndDisable_QueueDomainPurges(string? local)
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
            ["Cache:DomainDefaults:Version"] = "v1",
            ["Cache:Domains:catalog:Version"] = local,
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

        reload.Provider!.SetAndReload(string.IsNullOrWhiteSpace(local)
            ? "Cache:DomainDefaults:Version" : "Cache:Domains:catalog:Version", "v2");
        await WaitForJobsAsync(queue, 1);
        reload.Provider.SetAndReload("Cache:Domains:catalog:VaryByHeaders:0", "X-Tenant");
        await WaitForJobsAsync(queue, 2);
        reload.Provider.SetAndReload("Cache:Domains:catalog:VaryByCookies:0", "theme");
        await WaitForJobsAsync(queue, 3);
        reload.Provider.SetAndReload("Cache:Domains:catalog:Edge:Enabled", "false");
        await WaitForJobsAsync(queue, 4);

        queue.Jobs.Should().HaveCount(4);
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

    private static WebApplication BuildCatalogApp(bool strict = false, bool authenticated = false,
        Action<ConfigurationManager>? configure = null, IEdgeInvalidationQueue? queue = null, ICacheIdentityContract? contract = null, bool revision = false,
        bool kestrel = false)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        // The net10 test output includes the sample appsettings.json with explicit catalog TTLs.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Namespace"] = "edge-test",
            ["Cache:EmitDiagnosticsHeaders"] = "true",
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
        if (kestrel)
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        else
            builder.WebHost.UseTestServer();
        configure?.Invoke(builder.Configuration);
        if (revision)
            builder.Services.AddEntityRevisionContract("row", (_, _) => ValueTask.FromResult<string?>(null));
        if (contract is not null)
            builder.Services.AddSingleton(contract);
        if (queue is not null)
            builder.Services.AddSingleton(queue);
        builder.Services.AddCacheOrchestrator(builder.Configuration);
        builder.Services.AddCacheOrchestratorEdge(
            builder.Configuration,
            edge => edge.AddCloudflare().AddVarnish());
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
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task AuthorizationSignal_ProtectsClientAndEdgeUnlessExplicitlyPublic(
        bool output, bool signal, bool varnish = false)
    {
        await using var app = BuildCatalogApp(configure: config =>
        {
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
            config["Cache:Domains:catalog:TreatAuthorizationAsAuthSignal"] = signal.ToString();
            config["Cache:Domains:catalog:VaryOutputCacheByUser"] = signal.ToString();
            if (varnish)
            {
                config["Cache:EdgeInstances:edge:Provider"] = "Varnish";
                config["Cache:EdgeInstances:edge:Varnish:PurgeUrl"] = "http://localhost/purge";
                config["Cache:EdgeInstances:edge:Varnish:ApiKey"] = "test";
            }
        });
        app.MapGet("/authorized", (RequestCounter calls) => calls.Increment()).CacheOutputWithDomain("catalog");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        foreach (string value in new[] { "one", "two", "one" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/authorized");
            request.Headers.Add("Authorization", "Test " + value);
            using var response = await client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            response.Headers.CacheControl!.Private.Should().Be(signal);
            response.Headers.Contains(varnish ? "xkey" : "Cache-Tag").Should().Be(!signal);
            if (varnish)
                response.Headers.GetValues("X-CacheOrchestrator-Edge-Cacheable").Single().Should().Be(signal ? "0" : "1");
            else if (signal)
                response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single().Should().Be("no-store");
        }
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(output ? signal ? 2 : 1 : 3);
    }

    [Theory]
    [InlineData("*", false, false)]
    [InlineData("*", true, true)]
    [InlineData("x-VIEW", false, true)]
    [InlineData("x-VIEW", true, false)]
    [InlineData("x-VIEW", true, true)]
    [InlineData("x-VIEW", true, true, true)]
    [InlineData("x-VIEW", false, false, true)]
    public async Task EndpointVary_OnlyReusesCoveredDimensions(string vary, bool covered, bool late, bool disableEmit = false)
    {
        await using var app = BuildCatalogApp(configure: config =>
        {
            if (covered)
                config["Cache:Domains:catalog:VaryByHeaders:0"] = "X-View";
            config["Cache:Domains:catalog:EmitResponseVary"] = (!disableEmit).ToString();
        });
        app.MapGet("/view", (HttpContext http, RequestCounter calls) =>
        {
            calls.Increment();
            Task WriteVary()
            {
                http.Response.Headers.Vary = new Microsoft.Extensions.Primitives.StringValues(["Accept, Accept-Encoding", vary]);
                return Task.CompletedTask;
            }
            if (late)
                http.Response.OnStarting(WriteVary);
            else
                _ = WriteVary();
            return Results.Text(http.Request.Headers["X-View"].FirstOrDefault() ?? "absent");
        }).CacheOutputWithDomain("catalog");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        bool edgeEligible = covered && vary != "*";
        foreach (string? value in new[] { "a", "b", null, "a", "b", null })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/view");
            if (value is not null)
                request.Headers.Add("X-View", value);
            using var response = await client.SendAsync(request, token);
            (await response.Content.ReadAsStringAsync(token)).Should().Be(value ?? "absent");
            response.Headers.Vary.Should().Contain(name => name.Equals(vary, StringComparison.OrdinalIgnoreCase));
            response.Headers.Contains("Cache-Tag").Should().Be(edgeEligible);
            if (!edgeEligible)
                response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single().Should().Be("no-store");
        }
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(edgeEligible && !disableEmit ? 3 : 6);
    }

    [Theory]
    [InlineData("no-cache", "no-store", true)]
    [InlineData("public, no-cache", "no-store", true, true)]
    [InlineData("public, max-age=0", "no-store", true)]
    [InlineData("s-maxage=0, max-age=30", "no-store", true, true)]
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
            if (expected == "private" && directives.Contains("max-age", StringComparison.Ordinal))
                response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(5));
            response.Headers.GetValues("X-CacheOrchestrator").Single().Should()
                .Contain("client=" + expected).And.Contain("oc=miss");
            response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single().Should().Be("no-store");
            response.Headers.Contains("Cache-Tag").Should().BeFalse();
        }
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(2);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true, true)]
    public async Task EntitySwitch_PreservesRouteAndRelatedEdgeTags(
        bool detail, bool data, bool output = true, bool changeDomain = false)
    {
        var queue = new RecordingEdgeInvalidationQueue();
        await using var app = BuildCatalogApp(configure: config =>
        {
            config["Cache:Domains:catalog:DataCache:Enabled"] = data.ToString();
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
            config["Cache:Domains:other:Version"] = "v1";
        }, queue: queue);
        var route = app.MapGet("/original/{id}", async (HttpContext http, IDomainDataCache cache, RequestCounter calls) =>
        {
            calls.Increment();
            if (changeDomain)
                http.RequestServices.GetRequiredService<IRequestDomainCacheOptions>().EnsureDomainOptions(http, "other");
            cache.SetEntityIdentity(http, "categories", "7");
            return await cache.GetOrSetEntityAsync<string>(http, _ => Task.FromResult<string?>("category"));
        });
        if (detail)
            route.CacheOutputWithDomain("catalog", "id", "products");
        else
            route.CacheOutputWithDomain("catalog", "products");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        var projector = new EdgeTagProjector();
        foreach (int id in new[] { 1, 1, 2, 2 })
        {
            using var response = await client.GetAsync("/original/" + id, token);
            response.EnsureSuccessStatusCode();
            string tags = string.Join(',', response.Headers.GetValues("Cache-Tag"));
            tags.Should().Contain(projector.Project("edge-test-edge-edge", "entitykind:catalog:products"));
            if (detail)
                tags.Should().Contain(projector.Project("edge-test-edge-edge", "entity:catalog:products:" + id));
            tags.Should().Contain(projector.Project("edge-test-edge-edge", "entity:catalog:categories:7"));
            response.Headers.Contains("X-CacheOrchestrator-Staged-Tags").Should().BeFalse();
        }
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(output ? 2 : 4);
        var invalidator = app.Services.GetRequiredService<ICacheOrchestratorInvalidator>();
        if (detail)
        {
            await invalidator.InvalidateEntityAsync("catalog", "products", 1, token);
            queue.Jobs.Should().Contain(job => job.Tags.Contains(
                projector.Project("edge-test-edge-edge", "entity:catalog:products:1")));
        }
        await invalidator.InvalidateEntityAsync("catalog", "categories", 7, token);
        queue.Jobs.Should().Contain(job => job.Tags.Contains(
            projector.Project("edge-test-edge-edge", "entity:catalog:categories:7")));
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    public async Task Streaming_EntityReadAfterFirstWrite_CompletesBody(bool output, bool data, bool edge)
    {
        await using var app = BuildCatalogApp(configure: config =>
        {
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
            config["Cache:Domains:catalog:DataCache:Enabled"] = data.ToString();
            config["Cache:Domains:catalog:Edge:Enabled"] = edge.ToString();
        });
        app.MapGet("/stream/{id}", async (HttpContext http, IDomainDataCache cache, RequestCounter factory) =>
        {
            // The late dependency cannot be advertised once the headers have been sent.
            http.Response.Headers.CacheControl = "no-store";
            await http.Response.WriteAsync("first-", http.RequestAborted);
            http.Response.HasStarted.Should().BeTrue();
            string? value = await cache.GetOrSetEntityAsync<string>(http, _ =>
            {
                factory.Increment();
                return Task.FromResult<string?>("last");
            }, http.RequestAborted);
            await http.Response.WriteAsync(value!, http.RequestAborted);
        }).CacheOutputWithDomain("catalog", "id", "products");

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        for (int i = 0; i < 2; i++)
        {
            using var response = await client.GetAsync("/stream/1", token);
            response.EnsureSuccessStatusCode();
            (await response.Content.ReadAsStringAsync(token)).Should().Be("first-last");
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            response.Headers.Contains("X-CacheOrchestrator-Staged-Tags").Should().BeFalse();
            response.Headers.Contains("Cache-Tag").Should().BeFalse();
        }
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(data ? 1 : 2);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ClearedResponse_RebuildsTagsWithoutCachingAnIncompleteSnapshot(bool output, bool changeIdentity)
    {
        await using var app = BuildCatalogApp(configure: config =>
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString());
        app.MapGet("/clear/{id}", async (HttpContext http, IDomainDataCache cache, RequestCounter calls) =>
        {
            calls.Increment();
            if (changeIdentity)
                cache.SetEntityIdentity(http, "categories", "7");
            var value = await cache.GetOrSetEntityAsync(http,
                _ => Task.FromResult(changeIdentity
                    ? EntityCache.Create("ok")
                    : EntityCache.Create("ok").DependsOn("categories", 7)), http.RequestAborted);
            http.Response.Clear();
            return Results.Text(value);
        }).CacheOutputWithDomain("catalog", "id", "products");

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        var projector = new EdgeTagProjector();
        for (int i = 0; i < 2; i++)
        {
            using var response = await client.GetAsync("/clear/1", token);
            response.EnsureSuccessStatusCode();
            string tags = string.Join(',', response.Headers.GetValues("Cache-Tag"));
            tags.Should().Contain(projector.Project("edge-test-edge-edge", "entity:catalog:products:1"))
                .And.Contain(projector.Project("edge-test-edge-edge", "entity:catalog:categories:7"));
            response.Headers.Contains("X-CacheOrchestrator-Staged-Tags").Should().BeFalse();
        }
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConditionalHit_KeepsValidatorAndBypassesEdgeWithoutStoredTags(bool varnish)
    {
        await using var app = BuildCatalogApp(configure: config =>
        {
            if (varnish)
            {
                config["Cache:EdgeInstances:edge:Provider"] = "Varnish";
                config["Cache:EdgeInstances:edge:Varnish:PurgeUrl"] = "http://localhost/purge";
                config["Cache:EdgeInstances:edge:Varnish:ApiKey"] = "test";
            }
        });
        app.MapGet("/conditional/{id}", async (HttpContext http, IDomainDataCache cache, RequestCounter calls) =>
        {
            calls.Increment();
            var value = await cache.GetOrSetEntityAsync(http,
                _ => Task.FromResult(EntityCache.Create("ok").DependsOn("categories", 7)), http.RequestAborted);
            http.Response.Headers.ETag = "\"v1\"";
            return Results.Text(value);
        }).CacheOutputWithDomain("catalog", "id", "products");

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        const string url = "/conditional/1";
        string tagHeader = varnish ? "xkey" : "Cache-Tag";
        using var first = await client.GetAsync(url, token);
        first.EnsureSuccessStatusCode();
        string tags = string.Join(',', first.Headers.GetValues(tagHeader));
        tags.Should().Contain(new EdgeTagProjector().Project("edge-test-edge-edge", "entity:catalog:categories:7"));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        using var conditional = await client.SendAsync(request, token);
        conditional.StatusCode.Should().Be(System.Net.HttpStatusCode.NotModified);
        conditional.Headers.ETag.Should().Be(first.Headers.ETag);
        conditional.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=hit");
        conditional.Headers.Contains("X-CacheOrchestrator-Staged-Tags").Should().BeFalse();
        conditional.Headers.Contains(tagHeader).Should().BeFalse();
        if (varnish)
            conditional.Headers.GetValues("X-CacheOrchestrator-Edge-Cacheable").Single().Should().Be("0");
        else
            conditional.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single().Should().Be("no-store");

        using var hit = await client.GetAsync(url, token);
        hit.EnsureSuccessStatusCode();
        string.Join(',', hit.Headers.GetValues(tagHeader)).Should().Be(tags);
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(1);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task MultipleEntityReads_EachDependencyEvictsResponse(bool data, bool repeatPrice)
    {
        await using var app = BuildCatalogApp(configure: config =>
            config["Cache:Domains:catalog:DataCache:Enabled"] = data.ToString(), queue: new RecordingEdgeInvalidationQueue());
        int price = 10;
        int stock = 1;
        app.MapGet("/summary/{id}", async (HttpContext http, IDomainDataCache cache, RequestCounter calls) =>
        {
            calls.Increment();
            async Task<int> ReadAsync(string kind, string id, int value)
            {
                cache.SetEntityIdentity(http, kind, id);
                return await cache.GetOrSetEntityAsync<int>(http, _ => Task.FromResult(value), http.RequestAborted);
            }
            int amount = await ReadAsync("prices", "2", price);
            int quantity = await ReadAsync("stock", "3", stock);
            if (repeatPrice)
                amount = await ReadAsync("prices", "2", price);
            return Results.Text($"{amount}-{quantity}");
        }).CacheOutputWithDomain("catalog", "id", "products");

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        var projector = new EdgeTagProjector();
        var invalidator = app.Services.GetRequiredService<ICacheOrchestratorInvalidator>();
        async Task CheckAsync(string expected, string status)
        {
            using var response = await client.GetAsync("/summary/1", token);
            response.EnsureSuccessStatusCode();
            (await response.Content.ReadAsStringAsync(token)).Should().Be(expected);
            response.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=" + status);
            string[] tags = string.Join(',', response.Headers.GetValues("Cache-Tag")).Split(',', StringSplitOptions.TrimEntries);
            tags.Should().OnlyHaveUniqueItems();
            foreach (string entity in new[] { "products:1", "prices:2", "stock:3" })
                tags.Should().Contain(projector.Project("edge-test-edge-edge", "entity:catalog:" + entity));
        }

        await CheckAsync("10-1", "miss");
        await CheckAsync("10-1", "hit");
        price = 20;
        await invalidator.InvalidateEntityAsync("catalog", "prices", 2, token);
        await CheckAsync("20-1", "miss");
        stock = 9;
        await invalidator.InvalidateEntityAsync("catalog", "stock", 3, token);
        await CheckAsync("20-9", "miss");
        await invalidator.InvalidateEntityAsync("catalog", "products", 1, token);
        await CheckAsync("20-9", "miss");
        app.Services.GetRequiredService<RequestCounter>().Value.Should().Be(4);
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

    [Theory]
    [InlineData(true, "red", "blue", "X-Catalog")]
    [InlineData(false, "blue", "red", "X-Catalog")]
    [InlineData(true, "blue", "red", "X-Catalog")]
    [InlineData(false, "red", "blue", "X-Catalog")]
    [InlineData(true, "red", "blue", "X-Api-Key")]
    public async Task TemplateHeader_SeparatesDownstreamVariants(bool output, string first, string second, string header)
    {
        await using var app = BuildCatalogApp(configure: config =>
        {
            foreach (string domain in new[] { "site-red", "site-blue" })
            {
                string prefix = "Cache:Domains:" + domain;
                config[prefix + ":OutputCache:Enabled"] = output.ToString();
                config[prefix + ":OutputCache:TtlSeconds"] = "120";
                config[prefix + ":ClientCache:Cacheability"] = "Public";
                config[prefix + ":ClientCache:TtlSeconds"] = "60";
                config[prefix + ":Edge:Enabled"] = "true";
                config[prefix + ":Edge:Instance"] = "edge";
                config[prefix + ":Edge:TtlSeconds"] = "600";
            }
        });
        int calls = 0;
        app.MapGet("/site", (HttpContext http) =>
        {
            calls++;
            return http.Request.Headers[header].ToString();
        }).CacheOutputWithDomainTemplate("site-{header:" + header + "}");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        foreach (string value in new[] { first, second, first })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/site");
            request.Headers.Add(header, value);
            using var response = await client.SendAsync(request, token);
            Assert.Equal(value, await response.Content.ReadAsStringAsync(token));
            if (header == "X-Api-Key")
                Assert.True(response.Headers.CacheControl!.NoStore);
            else
            {
                Assert.True(response.Headers.CacheControl!.Public);
                Assert.Single(response.Headers.Vary, h => h.Equals(header, StringComparison.OrdinalIgnoreCase));
            }
            Assert.Equal("no-store", response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single());
        }
        Assert.Equal(output ? 2 : 3, calls);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("unknown", true)]
    public async Task TemplateUnresolved_EnforcesFinalPolicy(string domain, bool late)
    {
        await using var app = BuildCatalogApp();
        int calls = 0;
        app.MapGet("/site", (HttpContext http) =>
        {
            Task Publish()
            {
                http.Response.Clear();
                http.Response.Headers.CacheControl = "public, max-age=180";
                http.Response.Headers["Cloudflare-CDN-Cache-Control"] = "public, max-age=600";
                return Task.CompletedTask;
            }
            if (late)
                http.Response.OnStarting(Publish);
            else
                _ = Publish();
            return (++calls).ToString();
        }).CacheOutputWithDomainTemplate("{query:site}");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        for (int i = 1; i <= 2; i++)
        {
            using var response = await client.GetAsync("/site?site=" + domain, token);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.False(response.Headers.Contains("Cloudflare-CDN-Cache-Control"));
            Assert.Contains("client=no-store", response.Headers.GetValues("X-CacheOrchestrator").Single());
            Assert.Equal(i.ToString(), await response.Content.ReadAsStringAsync(token));
        }
    }

    [Fact]
    public async Task AutomaticVersions_IsolateFillsAtIdenticalAndReversedTimes()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:Domains:catalog:Version"] = "1",
            ["Cache:Domains:catalog:OutputCache:Enabled"] = "false",
            ["Cache:Domains:catalog:DataCache:Enabled"] = "true"
        });
        builder.Services.AddCacheOrchestrator(builder.Configuration);
        await using var app = builder.Build();
        app.UseCacheOrchestrator();
        int calls = 0;
        app.MapGet("/read", (HttpContext http, IDomainDataCache cache) =>
            cache.GetOrSetAsync(http, _ => Task.FromResult("fresh" + ++calls), http.RequestAborted))
            .CacheOutputWithDomain("catalog");
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        var api = app.Services.GetRequiredService<ICacheOrchestratorManagement>();
        async Task<string> Bump(string? value = null) =>
            (await api.SetVersionAsync("catalog", new() { Version = value }, token)).Effective.Version;
        string first = await Bump();
        Assert.Equal("fresh1", await client.GetStringAsync("/read", token));
        Assert.Equal("fresh1", await client.GetStringAsync("/read", token));
        string second = await Bump();
        Assert.Equal("fresh2", await client.GetStringAsync("/read", token));
        clock.Advance(TimeSpan.FromMinutes(-1));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 12).Select(async _ =>
        {
            await start.Task;
            return await Bump();
        }).ToArray();
        start.SetResult();
        var stamps = await Task.WhenAll(tasks);
        Assert.Equal(14, stamps.Append(first).Append(second).Distinct().Count());
        Assert.Contains(api.GetDomain("catalog")!.Version, stamps);
        Assert.Equal("fixed", await Bump("fixed"));
        Assert.Equal("fixed", await Bump("fixed"));
    }

    [Theory]
    [InlineData(true, "CATALOG", "catalog")]
    [InlineData(true, "catalog", "CATALOG")]
    [InlineData(false, "CATALOG", "catalog")]
    [InlineData(false, "catalog", "CATALOG")]
    public async Task TemplateHeader_RawValuesIsolateBothCaches(bool output, string first, string second)
    {
        await using var app = BuildCatalogApp(configure: c => c["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString());
        int fills = 0;
        app.MapGet("/selector", (HttpContext http, IDomainDataCache cache) =>
        {
            http.Response.OnStarting(() =>
            {
                http.Response.Headers.Vary = "Accept-Encoding, X-View";
                return Task.CompletedTask;
            });
            return cache.GetOrSetAsync(http, _ =>
            {
                fills++;
                return Task.FromResult(http.Request.Headers["X-View"].ToString());
            }, http.RequestAborted);
        }).CacheOutputWithDomainTemplate("{header:X-View}");

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        foreach (string value in new[] { first, second, first })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/selector");
            request.Headers.Add("X-View", value);
            using var response = await client.SendAsync(request, token);
            Assert.Equal(value, await response.Content.ReadAsStringAsync(token));
            Assert.True(response.Headers.CacheControl!.Public);
        }
        Assert.Equal(2, fills);
    }

    [Theory]
    [InlineData("X-Api-Key")]
    [InlineData("X-Catalog")]
    public async Task TemplateHeader_UnboundGetPreventsPublicReplay(string name)
    {
        await using var app = BuildCatalogApp();
        app.MapMethods("/selector", ["GET", "POST"], (HttpContext http) =>
        {
            http.Response.OnStarting(() =>
            {
                http.Response.Headers.CacheControl = "public, max-age=60";
                http.Response.Headers["Cloudflare-CDN-Cache-Control"] = "public, max-age=600";
                return Task.CompletedTask;
            });
            return "content";
        }).CacheOutputWithDomainTemplate("{header:" + name + "}").WithCacheIdentity(["POST"], CacheIdentities.Url);
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add(name, "catalog");
        using var response = await client.GetAsync("/selector", token);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("no-store", response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ContentHash_IsServerOnlyOnKestrel(bool output, bool varnish)
    {
        await using var app = BuildCatalogApp(kestrel: true, configure: config =>
        {
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
            config["Cache:Domains:catalog:ClientCache:TtlSeconds"] = "60";
            if (varnish)
            {
                config["Cache:EdgeInstances:edge:Provider"] = "Varnish";
                config["Cache:EdgeInstances:edge:Varnish:PurgeUrl"] = "http://localhost/purge";
                config["Cache:EdgeInstances:edge:Varnish:ApiKey"] = "test";
            }
        });
        int calls = 0, fills = 0;
        app.MapMethods("/body", ["GET", "POST"], async (HttpContext http, IDomainDataCache cache) =>
        {
            calls++;
            using var reader = new StreamReader(http.Request.Body, leaveOpen: true);
            string body = await reader.ReadToEndAsync(http.RequestAborted);
            return await cache.GetOrSetAsync(http, _ =>
            {
                fills++;
                return Task.FromResult(body);
            }, http.RequestAborted);
        }).CacheOutputWithDomain("catalog").WithContentHashCacheIdentity(["GET", "POST"], maxBodyBytes: 4);

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
        {
            foreach (bool chunked in new[] { false, true })
            {
                using var first = await SendAsync("A");
                using var repeat = await SendAsync("A");
                using var other = await SendAsync("B");
                using var conditional = await SendAsync("B", first.Headers.ETag?.ToString() ?? "\"legacy\"");
                using var large = await SendAsync("large");
                using var again = await SendAsync("large");
                foreach (var response in new[] { first, repeat, other, conditional, large, again })
                {
                    Assert.Null(response.Headers.ETag);
                    Assert.True(response.Headers.CacheControl!.NoStore);
                    Assert.Equal(varnish ? "0" : "no-store", response.Headers.GetValues(
                        varnish ? "X-CacheOrchestrator-Edge-Cacheable" : "Cloudflare-CDN-Cache-Control").Single());
                }

                async Task<HttpResponseMessage> SendAsync(string text, string? validator = null)
                {
                    using var request = new HttpRequestMessage(method, "/body?chunked=" + chunked)
                    {
                        Content = new StringContent(text)
                    };
                    request.Headers.TransferEncodingChunked = chunked;
                    if (validator is not null)
                        request.Headers.Add("If-None-Match", validator);
                    var response = await client.SendAsync(request, token);
                    Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
                    Assert.Equal(text, await response.Content.ReadAsStringAsync(token));
                    return response;
                }
            }
        }
        Assert.Equal(16, fills);
        Assert.Equal(output ? 16 : 24, calls);
    }

    [Fact]
    public async Task CrossDomainRead_InvalidateSourceAndResponseTagsAfterWrite()
    {
        var queue = new RecordingEdgeInvalidationQueue();
        await using var app = BuildCatalogApp(configure: config =>
        {
            config["Cache:Domains:prices:DataCache:Enabled"] = "true";
            config["Cache:Domains:prices:DataCache:TtlSeconds"] = "60";
        }, queue: queue);
        int calls = 0, fills = 0;
        string price = "10";
        app.MapGet("/price/{id}", async (HttpContext http, IDomainDataCache cache, IRequestDomainCacheOptions options) =>
        {
            calls++;
            options.EnsureDomainOptions(http, "prices");
            return Results.Text(await cache.GetOrSetEntityAsync<string>(http, _ =>
            {
                fills++;
                return Task.FromResult<string?>(price);
            }, http.RequestAborted));
        }).CacheOutputWithDomain("catalog", "id", "product");

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        var invalidator = app.Services.GetRequiredService<ICacheOrchestratorInvalidator>();
        Assert.Equal("10", await client.GetStringAsync("/price/1", token));
        await invalidator.InvalidateEntityAsync("catalog", "product", 1, token);
        Assert.Equal("10", await client.GetStringAsync("/price/1", token));
        Assert.Equal(1, fills);
        Assert.Equal(2, calls);

        price = "20";
        Assert.True((await invalidator.InvalidateEntityAsync("prices", "product", 1, token)).Succeeded);
        Assert.Equal("10", await client.GetStringAsync("/price/1", token));
        Assert.Equal(2, calls);
        Assert.True((await invalidator.InvalidateEntityAsync("catalog", "product", 1, token)).Succeeded);
        Assert.Equal("20", await client.GetStringAsync("/price/1", token));
        Assert.Equal(2, fills);
        Assert.Equal(3, calls);
        string tag = new EdgeTagProjector().Project("edge-test-edge-edge", "entity:catalog:product:1");
        Assert.Equal(2, queue.Jobs.Count(job => job.Tags.Contains(tag)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VersionChange_ReportsQueueTimeoutAndAllowsExplicitRetry(bool edge)
    {
        var queue = new TimeoutQueue();
        await using var app = BuildCatalogApp(configure: config =>
        {
            config["Cache:Admin:Enabled"] = "true";
            config["Cache:Admin:ApiKey"] = "test-key";
            config["Cache:Domains:catalog:Edge:Enabled"] = edge.ToString();
        }, queue: queue);
        app.MapCacheOrchestratorAdmin();
        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-CacheOrchestrator-Admin-Key", "test-key");
        const string url = "/cache-admin/local/domains/catalog/version";
        queue.Full = true;
        int before = queue.Attempts;
        using var first = await client.PostAsJsonAsync(url, new AdminVersionRequest(), token);
        Assert.Equal(edge ? 503 : 200, (int)first.StatusCode);
        Assert.Equal(edge ? 1 : 0, queue.Attempts - before);
        string json = await first.Content.ReadAsStringAsync(token);
        Assert.DoesNotContain("private detail", json);
        using var doc = JsonDocument.Parse(json);
        var result = doc.RootElement;
        if (edge)
        {
            Assert.True(result.GetProperty("localApplied").GetBoolean());
            result = result.GetProperty("result");
            Assert.Contains("timed out", result.GetProperty("localInvalidationErrors")[0].GetString());
        }
        string? stamp = result.GetProperty("effective").GetProperty("version").GetString();
        Assert.StartsWith("rt-", stamp);
        queue.Full = false;
        using var retry = await client.PostAsJsonAsync(url, new AdminVersionRequest { Version = stamp }, token);
        Assert.Equal(200, (int)retry.StatusCode);
        var applied = await retry.Content.ReadFromJsonAsync<AdminDomainMutationResultDto>(token);
        Assert.Equal(stamp, applied!.Effective.Version);
        Assert.Empty(applied.LocalInvalidationErrors);
        Assert.Equal(edge ? 2 : 0, queue.Attempts - before);
    }

    private sealed class TimeoutQueue : IEdgeInvalidationQueue
    {
        public bool Full { get; set; }
        public int Attempts { get; private set; }

        public ValueTask EnqueueAsync(EdgeInvalidationJob job, CancellationToken cancellationToken)
        {
            Attempts++;
            return Full ? ValueTask.FromException(new TimeoutException("private detail")) : ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task TemplateHeader_SeparatesAbsentAndEmptyOnKestrel(bool output, bool configured)
    {
        await using var app = BuildCatalogApp(kestrel: true, configure: config =>
        {
            config["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
            if (configured)
                config["Cache:Domains:catalog:VaryByHeaders:0"] = "X-View";
        });
        int calls = 0, fills = 0;
        app.MapGet("/view/{order}", (HttpContext http, IDomainDataCache cache) =>
        {
            calls++;
            http.Response.OnStarting(() =>
            {
                http.Response.Headers.Vary = "Accept, Accept-Encoding, X-View";
                return Task.CompletedTask;
            });
            return cache.GetOrSetAsync(http, _ =>
            {
                fills++;
                return Task.FromResult("value=" + (http.Request.Headers["X-View"].FirstOrDefault() ?? "absent"));
            }, http.RequestAborted);
        }).CacheOutputWithDomainTemplate("catalog{header:X-View}");

        var token = TestContext.Current.CancellationToken;
        await app.StartAsync(token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        foreach (bool reverse in new[] { false, true })
        {
            string?[] values = reverse ? ["", null, "-"] : [null, "", "-"];
            foreach (string? value in values.Concat(values))
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/view/" + reverse);
                if (value is not null)
                    Assert.True(request.Headers.TryAddWithoutValidation("X-View", value));
                using var response = await client.SendAsync(request, token);
                Assert.Equal("value=" + (value ?? "absent"), await response.Content.ReadAsStringAsync(token));
                Assert.True(response.Headers.CacheControl!.Public);
                Assert.Contains("X-View", response.Headers.Vary);
            }
        }
        Assert.Equal(6, fills);
        Assert.Equal(output ? 6 : 12, calls);
    }
}
