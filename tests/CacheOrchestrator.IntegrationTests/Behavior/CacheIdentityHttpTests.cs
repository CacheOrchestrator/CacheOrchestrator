using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Entity;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.Identity;
using CacheOrchestrator.OutputCache;
using CacheOrchestrator.Vary;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Security.Claims;
using System.Text;

namespace CacheOrchestrator.IntegrationTests.Behavior;

/// <summary>
/// Endpoint cache identity: content-hash POST caching, unbound create POST stays uncached,
/// fluent duplicate methods fail before traffic.
/// </summary>
public class CacheIdentityHttpTests
{
    private static Dictionary<string, string?> Base(string domain) => new()
    {
        ["Cache:OutputCache:Provider"] = "InMemory",
        ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
        ["Cache:EmitDiagnosticsHeaders"] = "true",
        [$"Cache:Domains:{domain}:Version"] = "v1",
        [$"Cache:Domains:{domain}:ClientCache:Cacheability"] = "Public",
        [$"Cache:Domains:{domain}:ClientCache:TtlSeconds"] = "60",
        [$"Cache:Domains:{domain}:ClientCache:TtlMinSeconds"] = "60",
        [$"Cache:Domains:{domain}:OutputCache:TtlSeconds"] = "120",
        [$"Cache:Domains:{domain}:DataCache:TtlSeconds"] = "300",
        [$"Cache:Domains:{domain}:FusionCache:JitterSeconds"] = "0",
    };

    [Fact]
    public async Task ContentHashPost_SameBody_SecondRequestIsHit()
    {
        string domain = "id-" + Guid.NewGuid().ToString("N");
        int hits = 0;

        await using WebApplication app = await CreateAppAsync(domain, map =>
        {
            map.MapPost("/graphql", async (HttpContext http) =>
            {
                Interlocked.Increment(ref hits);
                string body = await new StreamReader(http.Request.Body).ReadToEndAsync(http.RequestAborted);
                return Results.Text(body);
            })
            .CacheOutputWithDomain(domain)
            .WithContentHashCacheIdentity(["POST"], maxBodyBytes: 65_536);
        });

        HttpClient client = app.GetTestClient();
        using StringContent content = new("{\"query\":\"{ ping }\"}", Encoding.UTF8, "application/json");

        HttpResponseMessage first = await client.PostAsync("/graphql", content, TestContext.Current.CancellationToken);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        first.Headers.TryGetValues("X-CacheOrchestrator", out IEnumerable<string>? x1).Should().BeTrue();
        string.Join(',', x1!).Should().Contain("oc=miss");

        using StringContent content2 = new("{\"query\":\"{ ping }\"}", Encoding.UTF8, "application/json");
        HttpResponseMessage second = await client.PostAsync("/graphql", content2, TestContext.Current.CancellationToken);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        second.Headers.TryGetValues("X-CacheOrchestrator", out IEnumerable<string>? x2).Should().BeTrue();
        string.Join(',', x2!).Should().Contain("oc=hit");

        Volatile.Read(ref hits).Should().Be(1);
    }

    [Fact]
    public async Task ContentHashPost_DifferentBodies_AreDistinctEntries()
    {
        string domain = "id-" + Guid.NewGuid().ToString("N");
        int hits = 0;

        await using WebApplication app = await CreateAppAsync(domain, map =>
        {
            map.MapPost("/graphql", async (HttpContext http) =>
            {
                Interlocked.Increment(ref hits);
                string body = await new StreamReader(http.Request.Body).ReadToEndAsync(http.RequestAborted);
                return Results.Text(body);
            })
            .CacheOutputWithDomain(domain)
            .WithContentHashCacheIdentity(["POST"]);
        });

        HttpClient client = app.GetTestClient();

        (await client.PostAsync(
            "/graphql",
            new StringContent("{\"q\":1}", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        (await client.PostAsync(
            "/graphql",
            new StringContent("{\"q\":2}", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();

        Volatile.Read(ref hits).Should().Be(2);
    }

    [Fact]
    public async Task CreatePost_SameDomain_WithoutIdentity_IsNotOutputCached()
    {
        string domain = "id-" + Guid.NewGuid().ToString("N");
        int hits = 0;

        await using WebApplication app = await CreateAppAsync(domain, map =>
        {
            map.MapPost("/api/products", () =>
            {
                Interlocked.Increment(ref hits);
                return Results.Ok(new { id = 1 });
            }).CacheOutputWithDomain(domain);
        });

        HttpClient client = app.GetTestClient();
        (await client.PostAsync("/api/products", new StringContent("{}"), TestContext.Current.CancellationToken))
            .EnsureSuccessStatusCode();
        (await client.PostAsync("/api/products", new StringContent("{}"), TestContext.Current.CancellationToken))
            .EnsureSuccessStatusCode();

        Volatile.Read(ref hits).Should().Be(2);
    }

    [Fact]
    public async Task FluentDuplicateMethods_ThrowDuringEndpointBuild()
    {
        string domain = "id-" + Guid.NewGuid().ToString("N");

        Func<Task> act = async () =>
        {
            await using WebApplication app = await CreateAppAsync(domain, map =>
            {
                map.MapPost("/x", () => Results.Ok())
                    .CacheOutputWithDomain(domain)
                    .WithCacheIdentity(["POST"], CacheIdentities.Url)
                    .WithContentHashCacheIdentity(["POST"]);
            });
        };

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*POST*");
    }

    [Fact]
    public async Task ContentHashPost_OversizedChunkedBody_BypassesCache_ButEndpointReadsFullBody()
    {
        string domain = "id-" + Guid.NewGuid().ToString("N");
        string payload = new string('x', 20);

        await using WebApplication app = await CreateAppAsync(domain, map =>
        {
            map.MapPost("/graphql", async (HttpContext http) =>
            {
                string body = await new StreamReader(http.Request.Body).ReadToEndAsync(http.RequestAborted);
                return Results.Text(body);
            })
            .CacheOutputWithDomain(domain)
            .WithContentHashCacheIdentity(["POST"], maxBodyBytes: 8);
        });

        HttpClient client = app.GetTestClient();
        using ChunkedStringContent content = new(payload);
        HttpResponseMessage response = await client.PostAsync("/graphql", content, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.Should().Be(payload);
        response.Headers.Vary.Should().Contain("Accept-Encoding");
        response.Headers.TryGetValues("X-CacheOrchestrator", out IEnumerable<string>? x).Should().BeTrue();
        string.Join(',', x!).Should().NotContain("oc=hit");
    }

    private sealed record SearchInput(string Query);

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    public async Task ContentHashPost_ModelBindingPreservesDataIdentity(
        bool attachPolicy, bool outputEnabled, bool chunked, bool useMiddleware)
    {
        const string domain = "search";
        int loads = 0;
        await using WebApplication app = await CreateAppAsync(domain, map =>
        {
            RouteHandlerBuilder endpoint = map.MapPost("/search", async (
                HttpContext http, SearchInput input, IDomainDataCache cache) =>
                Results.Text(await cache.GetOrSetAsync(http, domain, _ =>
                {
                    Interlocked.Increment(ref loads);
                    return Task.FromResult(input.Query);
                }, http.RequestAborted)));
            if (attachPolicy)
                endpoint.CacheOutputWithDomain(domain);
            endpoint.WithContentHashCacheIdentity(["POST"]);
        }, outputEnabled, useMiddleware);

        using HttpClient client = app.GetTestClient();
        foreach (string term in new[] { "lime", "blue", "blue" })
        {
            string json = System.Text.Json.JsonSerializer.Serialize(new SearchInput(term));
            using HttpContent content = chunked
                ? new ChunkedStringContent(json)
                : new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/search", content, TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be(term);
        }
        // Without middleware the first cache call sees an already consumed, forward-only body.
        loads.Should().Be(useMiddleware ? 2 : 3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentHashPost_DataOnly_DistinguishesEmptyAndFullBodiesAndBypassesOversize(bool chunked)
    {
        const string domain = "search";
        int loads = 0;
        await using WebApplication app = await CreateAppAsync(domain, map =>
        {
            map.MapPost("/search", async (HttpContext http, IDomainDataCache cache) =>
            {
                using var reader = new StreamReader(http.Request.Body, leaveOpen: true);
                string text = await reader.ReadToEndAsync(http.RequestAborted);
                long? position = http.Request.Body.CanSeek ? http.Request.Body.Position : null;
                string value = await cache.GetOrSetAsync(http, _ =>
                {
                    Interlocked.Increment(ref loads);
                    return Task.FromResult(text);
                }, http.RequestAborted);
                if (position.HasValue)
                    http.Request.Body.Position.Should().Be(position.Value);
                return Results.Text(value);
            }).CacheOutputWithDomain(domain).WithContentHashCacheIdentity(["POST"], maxBodyBytes: 4);
        }, outputEnabled: false);

        using HttpClient client = app.GetTestClient();
        foreach (string term in new[] { "", "", "lime", "blue", "blue", "oversize", "oversize" })
        {
            using HttpContent content = chunked ? new ChunkedStringContent(term) : new StringContent(term);
            using var response = await client.PostAsync("/search", content, TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be(term);
        }
        loads.Should().Be(5);
    }

    private sealed class ChunkedStringContent : HttpContent
    {
        private readonly byte[] _payload;

        public ChunkedStringContent(string payload)
        {
            _payload = Encoding.UTF8.GetBytes(payload);
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(_payload).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task UnknownContractName_FailsWhenResolved()
    {
        string domain = "id-" + Guid.NewGuid().ToString("N");

        await using WebApplication app = await CreateAppAsync(domain, map =>
        {
            map.MapPost("/search", () => Results.Ok())
                .CacheOutputWithDomain(domain)
                .WithCacheIdentity(["POST"], "missing-contract");
        });

        EndpointDataSource dataSource = app.Services.GetRequiredService<EndpointDataSource>();
        CacheIdentityEndpointMetadata? meta = dataSource.Endpoints
            .Select(e => e.Metadata.GetMetadata<CacheIdentityEndpointMetadata>())
            .FirstOrDefault(m => m is not null);
        meta.Should().NotBeNull("identity metadata should be present after the host starts");

        // Startup may defer resolution until ApplicationStarted; force the same path explicitly.
        meta.IsResolved.Should().BeFalse(
            "unknown contract must not mark identity metadata as resolved");

        Action resolve = () => CacheIdentityEndpointResolver.ResolveAll(app.Services);
        resolve.Should().Throw<InvalidOperationException>()
            .WithMessage("*missing-contract*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revision_IsolatesLateFillsAndPreviouslyWarmedPeers(bool hybrid)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? revision = "old";
        int reads = 0;
        async Task<WebApplication> StartAsync(bool blockFirst)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            var settings = Base("catalog");
            settings["Cache:Domains:catalog:ClientCache:Cacheability"] = "NoStore";
            settings["Cache:Domains:catalog:OutputCache:ETagMode"] = "None";
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
            if (hybrid)
            {
                builder.Services.AddHybridCache();
                builder.Services.AddCacheOrchestratorHybridCache();
            }
            else
                builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
            builder.Services.AddEntityRevisionContract("row", (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return ValueTask.FromResult<string?>(Volatile.Read(ref revision));
            });
            var app = builder.Build();
            app.UseCacheOrchestrator();
            app.MapGet("/products/{id}", (HttpContext http, IDomainDataCache cache) =>
                cache.GetOrSetEntityAsync<string>(http, async token =>
                {
                    string value = Volatile.Read(ref revision) ?? "uncached";
                    if (blockFirst && entered.TrySetResult())
                        await resume.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                    return value;
                }, http.RequestAborted))
                .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "products")
                .WithCacheIdentity(["GET", "HEAD"], "row");
            await app.StartAsync(cancellationToken);
            return app;
        }

        await using var a = await StartAsync(true);
        await using var b = await StartAsync(false);
        using var first = a.GetTestClient();
        using var peer = b.GetTestClient();
        const string path = "/products/42";
        (await peer.GetStringAsync(path, cancellationToken)).Should().Be("old");
        var inFlight = first.GetStringAsync(path, cancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            Volatile.Write(ref revision, "new");
            await a.Services.GetRequiredService<ICacheOrchestratorInvalidator>()
                .InvalidateEntityAsync("catalog", "products", 42, cancellationToken);
        }
        finally
        {
            resume.TrySetResult();
        }
        (await inFlight).Should().Be("old");
        (await first.GetStringAsync(path, cancellationToken)).Should().Be("new");
        (await peer.GetStringAsync(path, cancellationToken)).Should().Be("new");
        using var hit = await first.GetAsync(path, cancellationToken);
        hit.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=hit");
        Volatile.Write(ref revision, null);
        using var missing = await first.GetAsync(path, cancellationToken);
        missing.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=bypass").And.Contain("dc=bypass");
        reads.Should().Be(6);
    }

    private sealed class TenantContributor(string key, bool hash = false) : ICacheVaryContributor
    {
        public void Contribute(CacheVaryContext context, ICacheVaryBuilder builder)
        {
            string value = context.HttpContext.Request.Headers["X-Tenant"].ToString();
            if (hash)
                builder.AddHashedValue(key, value);
            else
                builder.AddValue(key, value);
        }
    }

    [Theory]
    [InlineData(true, "auth-user", true)]
    [InlineData(false, "auth-user", true)]
    [InlineData(true, "Auth-User", true)]
    [InlineData(false, "Auth-User", true)]
    [InlineData(true, "auth-user", false)]
    [InlineData(false, "auth-user", false)]
    [InlineData(true, "cookie:view", true)]
    [InlineData(false, "cookie:view", false)]
    [InlineData(true, "hdr:X-Api-Key", false)]
    [InlineData(false, "hdr:X-Api-Key", true)]
    [InlineData(true, "normalized:accept", true)]
    [InlineData(false, "normalized:accept", false)]
    public async Task ReservedDimension_KeepsBothContributorAndBuiltInValue(bool output, string key, bool strict)
    {
        var token = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var settings = Base("catalog");
        settings["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
        settings["Cache:Domains:catalog:AuthBypassMode"] = "Never";
        settings["Cache:Domains:catalog:RequireAllAuthClaims"] = strict.ToString();
        settings["Cache:Domains:catalog:VaryByAuthClaims:0"] = "sub";
        settings["Cache:Domains:catalog:VaryByCookies:0"] = "view";
        settings["Cache:Domains:catalog:VaryByHeaders:0"] = "X-Api-Key";
        settings["Cache:Domains:catalog:AcceptNormalizationList:0"] = "application/json";
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddSingleton<ICacheVaryContributor>(new TenantContributor(key, hash: !output));
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
        builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
        await using var app = builder.Build();
        app.Use((HttpContext http, RequestDelegate next) =>
        {
            var subject = new Claim("sub", http.Request.Headers["X-Subject"].ToString());
            http.User = new ClaimsPrincipal(new ClaimsIdentity([subject], "test"));
            return next(http);
        });
        app.UseCacheOrchestrator();
        int calls = 0;
        app.MapGet("/account", (HttpContext http, IDomainDataCache cache) =>
            cache.GetOrSetAsync(http, _ => Task.FromResult($"value-{++calls}"), http.RequestAborted))
            .CacheOutputWithDomain("catalog");
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        async Task<string> ReadAsync(string variant, string tenant)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/account");
            request.Headers.Add("X-Subject", key.Equals("auth-user", StringComparison.OrdinalIgnoreCase) ? variant : "alice");
            if (key == "cookie:view")
                request.Headers.Add("Cookie", "view=" + variant);
            if (key == "hdr:X-Api-Key")
                request.Headers.Add("X-Api-Key", variant);
            if (key == "normalized:accept")
                request.Headers.Add("Accept", variant == "alice" ? "application/json" : "text/plain");
            request.Headers.Add("X-Tenant", tenant);
            using var response = await client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(token);
        }
        Assert.Equal("value-1", await ReadAsync("alice", "one"));
        Assert.Equal("value-2", await ReadAsync("alice", "two"));
        Assert.Equal("value-3", await ReadAsync("bob", "two"));
        Assert.Equal("value-1", await ReadAsync("alice", "one"));
        Assert.Equal("value-4", await ReadAsync("alice", ""));
        Assert.Equal("value-4", await ReadAsync("alice", ""));
    }

    [Theory]
    [InlineData(true, "remove")]
    [InlineData(true, "duplicate")]
    [InlineData(true, "replace")]
    [InlineData(false, "remove")]
    [InlineData(false, "duplicate")]
    [InlineData(false, "replace")]
    public async Task StrictClaims_ChangedDuringRevision_BypassesBothCaches(bool output, string change)
    {
        var token = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var settings = Base("catalog");
        settings["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
        settings["Cache:Domains:catalog:AuthBypassMode"] = "Never";
        settings["Cache:Domains:catalog:RequireAllAuthClaims"] = "true";
        settings["Cache:Domains:catalog:VaryByAuthClaims:0"] = "sub";
        settings["Cache:Domains:catalog:VaryByAuthClaims:1"] = "tenant";
        settings["Cache:Domains:catalog:DataCacheRespectAuthBypass"] = "false";
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
        builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
        builder.Services.AddEntityRevisionContract("row", async (context, _) =>
        {
            await Task.Yield();
            var identity = (ClaimsIdentity)context.HttpContext.User.Identity!;
            if (change != "duplicate")
                identity.RemoveClaim(identity.FindFirst("sub")!);
            if (change != "remove")
                identity.AddClaim(new Claim("sub", "bob"));
            return "v1";
        });
        await using var app = builder.Build();
        app.Use((HttpContext http, RequestDelegate next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "alice"), new Claim("tenant", "one")], "test"));
            return next(http);
        });
        app.UseCacheOrchestrator();
        int calls = 0;
        app.MapGet("/products/{id}", async (HttpContext http, IDomainDataCache cache) =>
        {
            var first = await cache.GetOrSetAsync(http, _ => Task.FromResult($"url-{++calls}"), http.RequestAborted);
            var second = await cache.GetOrSetEntityAsync<string>(http, _ => Task.FromResult<string?>($"id-{++calls}"), http.RequestAborted);
            return $"{first}/{second}";
        }).CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "products")
            .WithCacheIdentity(["GET"], "row");
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        Assert.Equal("url-1/id-2", await client.GetStringAsync("/products/42", token));
        using var response = await client.GetAsync("/products/42", token);
        Assert.Equal("url-3/id-4", await response.Content.ReadAsStringAsync(token));
        Assert.Contains(output ? "oc=bypass" : "oc=off", response.Headers.GetValues("X-CacheOrchestrator").Single());
    }

    [Fact]
    public async Task Revision_RefreshesOnEntitySwitch_IncludingMissingRevision()
    {
        var token = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var settings = Base("catalog");
        settings["Cache:Domains:catalog:OutputCache:Enabled"] = "false";
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
        builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
        string? revision = "old";
        List<string?> reads = [];
        builder.Services.AddEntityRevisionContract("row", (context, _) =>
        {
            string? id = context.HttpContext.Features.Get<CacheOrchestrator.Configuration.ICacheOrchestratorFeature>()?.ResourceId;
            reads.Add(id);
            return ValueTask.FromResult<string?>(id == "42" ? "fixed" : revision);
        });
        await using var app = builder.Build();
        app.UseCacheOrchestrator();
        app.MapGet("/products", async (HttpContext http, IDomainDataCache cache) =>
        {
            cache.SetEntityIdentity(http, "products", "42");
            await cache.GetOrSetEntityAsync<string>(http, _ => Task.FromResult<string?>("first"), http.RequestAborted);
            cache.SetEntityIdentity(http, "products", "43");
            return await cache.GetOrSetEntityAsync<string>(http, _ => Task.FromResult<string?>(revision ?? "missing"), http.RequestAborted);
        }).CacheOutputWithDomain("catalog").WithCacheIdentity(["GET"], "row");
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        Assert.Equal("old", await client.GetStringAsync("/products", token));
        revision = null;
        Assert.Equal("missing", await client.GetStringAsync("/products", token));
        revision = "fresh";
        Assert.Equal("fresh", await client.GetStringAsync("/products", token));
        Assert.Equal(["42", "43", "42", "43", "42", "43"], reads);
    }

    [Theory]
    [InlineData("binary")]
    [InlineData("time")]
    [InlineData("number")]
    [InlineData("text")]
    public async Task TypedIds_HaveIndependentHitsAndEvictions(string kind)
    {
        object Id(int i) => kind switch
        {
            "binary" => new byte[] { 0, (byte)i },
            "time" => DateTime.UnixEpoch.AddTicks(i),
            "number" => i,
            _ => $"id-{i}"
        };
        var token = TestContext.Current.CancellationToken;
        int calls = 0;
        await using var app = await CreateAppAsync("catalog", map =>
        {
            map.MapGet("/items/{id:int}", (HttpContext http, IDomainDataCache cache, int id) =>
            {
                cache.SetEntityIdentity(http, kind, Id(id));
                return cache.GetOrSetEntityAsync<string>(http,
                    _ => Task.FromResult<string?>($"{id}/{++calls}"), http.RequestAborted);
            }).CacheOutputWithDomain("catalog");
        }, outputEnabled: false);
        using var client = app.GetTestClient();
        var invalidator = app.Services.GetRequiredService<ICacheOrchestratorInvalidator>();
        Task<string> Read(int i) => client.GetStringAsync($"/items/{i}", token);
        Assert.Equal("1/1", await Read(1));
        Assert.Equal("2/2", await Read(2));
        Assert.Equal("1/1", await Read(1));
        await invalidator.InvalidateEntityAsync("catalog", kind, Id(1), token);
        Assert.Equal("2/2", await Read(2));
        Assert.Equal("1/3", await Read(1));
        await invalidator.InvalidateEntitiesAsync("catalog", kind, new[] { Id(2) }, token);
        Assert.Equal("1/3", await Read(1));
        Assert.Equal("2/4", await Read(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArrayDependency_EvictsBothLayers(bool output)
    {
        int calls = 0, requests = 0;
        var token = TestContext.Current.CancellationToken;
        await using var app = await CreateAppAsync("catalog", map =>
        {
            map.MapGet("/items/{id}", (HttpContext http, IDomainDataCache cache) =>
            {
                requests++;
                return cache.GetOrSetEntityAsync<string>(http, _ => Task.FromResult(
                    EntityCache.Create($"value-{++calls}").DependsOn("tags", new[] { 7, 19 })), http.RequestAborted);
            }).CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "items");
        }, output);
        using var client = app.GetTestClient();
        var invalidator = app.Services.GetRequiredService<ICacheOrchestratorInvalidator>();
        Task<string> Read() => client.GetStringAsync("/items/42", token);
        Assert.Equal("value-1", await Read());
        Assert.Equal("value-1", await Read());
        Assert.Equal(output ? 1 : 2, requests);
        await invalidator.InvalidateEntityAsync("catalog", "tags", 7, token);
        Assert.Equal("value-2", await Read());
        await invalidator.InvalidateEntityAsync("catalog", "tags", 19, token);
        Assert.Equal("value-3", await Read());
    }

    private static async Task<WebApplication> CreateAppAsync(
        string domain,
        Action<WebApplication> map,
        bool outputEnabled = true,
        bool useMiddleware = true)
    {
        var settings = Base(domain);
        settings[$"Cache:Domains:{domain}:OutputCache:Enabled"] = outputEnabled.ToString();
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCacheOrchestratorAspNetCore(config, enableMvcConvention: false);
        builder.Services.AddCacheOrchestratorFusionCache(config);

        WebApplication app = builder.Build();
        app.UseRouting();
        if (useMiddleware)
            app.UseCacheOrchestrator();
        map(app);

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
