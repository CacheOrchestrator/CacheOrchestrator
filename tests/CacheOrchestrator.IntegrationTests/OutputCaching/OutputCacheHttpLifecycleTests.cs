using CacheOrchestrator.Configuration;
using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Entity;
using CacheOrchestrator.Identity;
using CacheOrchestrator.IntegrationTests.Infrastructure;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.OutputCache;
using CacheOrchestrator.Vary;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Security.Claims;

namespace CacheOrchestrator.IntegrationTests.OutputCaching;

/// <summary>
/// HTTP lifecycle coverage for Output Cache (TestServer + HttpClient): TTL expiry vs Fusion,
/// no-store, auth bypass / per-user vary, ETag modes, status codes, methods, entity tags,
/// domain templates, dynamic domains, and host vary.
/// </summary>
public class OutputCacheHttpLifecycleTests
{
    private sealed class HitCounter
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Increment() => Interlocked.Increment(ref _count);
    }

    private sealed class FactoryCounter
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Increment() => Interlocked.Increment(ref _count);
    }

    private static async Task<(HttpClient Client, WebApplication App)> StartAsync(
        Dictionary<string, string?> configValues,
        Action<WebApplication> map,
        bool attachTestUserMiddleware = false,
        ICacheVaryContributor? varyContributor = null,
        IConfigurationSource? overrides = null,
        Action<IServiceCollection>? configureServices = null, string? pathBase = null)
    {
        IConfigurationBuilder configuration = new ConfigurationBuilder().AddInMemoryCollection(configValues);
        if (overrides is not null)
            configuration.Add(overrides);
        IConfigurationRoot config = configuration.Build();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddCacheOrchestratorAspNetCore(config);
        builder.Services.AddCacheOrchestratorFusionCache(config);
        builder.Services.AddSingleton<HitCounter>();
        builder.Services.AddSingleton<FactoryCounter>();
        configureServices?.Invoke(builder.Services);
        if (varyContributor is not null)
            builder.Services.AddSingleton(varyContributor);

        WebApplication app = builder.Build();
        if (pathBase is not null)
            app.UsePathBase(pathBase);
        app.UseRouting();

        if (attachTestUserMiddleware)
        {
            // Sets an authenticated principal from X-Test-User for AuthBypassMode / vary-by-user scenarios.
            app.Use(async (ctx, next) =>
            {
                if (ctx.Request.Headers.TryGetValue("X-Test-User", out Microsoft.Extensions.Primitives.StringValues user)
                    && !string.IsNullOrWhiteSpace(user))
                {
                    ClaimsIdentity identity = new(
                        [new Claim(ClaimTypes.Name, user.ToString())],
                        authenticationType: "test");
                    if (ctx.Request.Headers.TryGetValue("X-Test-Tenant", out var tenant))
                        identity.AddClaim(new Claim("tenant", tenant.ToString()));
                    if (ctx.Request.Headers.TryGetValue("X-Test-Subject", out var subject))
                        identity.AddClaim(new Claim("sub", subject.ToString()));
                    ctx.User = new ClaimsPrincipal(identity);
                }

                await next();
            });
        }

        app.UseCacheOrchestrator();
        map(app);

        await app.StartAsync(TestContext.Current.CancellationToken);
        return (app.GetTestClient(), app);
    }

    private static Dictionary<string, string?> BaseConfig(string domain, Action<Dictionary<string, string?>>? extra = null)
    {
        Dictionary<string, string?> d = new()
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
            [$"Cache:Domains:{domain}:FusionCache:EagerRefreshRatio"] = "0",
        };
        extra?.Invoke(d);
        return d;
    }

    [Theory]
    [InlineData("Accept", "text/html", "application/json")]
    [InlineData("X-Sort", "name", "date")]
    public async Task RepeatedHeaderValues_PreserveOrderAndBoundaries(string header, string first, string second)
    {
        var config = BaseConfig("catalog");
        if (header == "Accept")
            config["Cache:Domains:catalog:DataCache:VaryByAccept"] = "true";
        else
            config["Cache:Domains:catalog:VaryByHeaders:0"] = header;

        var (client, app) = await StartAsync(config, host =>
        {
            host.MapGet("/ordered", async (HttpContext http, IDomainDataCache cache) =>
                await cache.GetOrSetAsync<string>(http, _ => Task.FromResult(
                    string.Join("|", http.Request.Headers[header].ToArray()))))
                .CacheOutputWithDomain("catalog");
        });
        await using var lifetime = app;
        using var httpClient = client;

        async Task CheckAsync(string[] values, string status)
        {
            string expected = string.Join("|", values);
            // HttpClient parses a comma-separated Accept value into separate values.
            var context = await app.GetTestServer().SendAsync(http =>
            {
                http.Request.Method = HttpMethods.Get;
                http.Request.Path = "/ordered";
                http.Request.Headers[header] = values;
            }, TestContext.Current.CancellationToken);
            context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
            using var reader = new StreamReader(context.Response.Body);
            (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be(expected);
            context.Response.Headers.GetCommaSeparatedValues("Vary").Should().Contain(header);
            context.Response.Headers["X-CacheOrchestrator"].Single().Should().Contain("oc=" + status);
        }

        await CheckAsync([first, second], "miss");
        await CheckAsync([second, first], "miss");
        await CheckAsync([second, first], "hit");
        await CheckAsync([first + "," + second], "miss");
        await CheckAsync([first, second], "hit");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedQueryValues_PreserveOrderAndBoundaries(bool allowlist)
    {
        var config = BaseConfig("catalog", settings =>
        {
            if (allowlist)
            {
                settings["Cache:Domains:catalog:VaryByQueryKeys:0"] = "sort";
                settings["Cache:Domains:catalog:VaryByQueryKeys:1"] = "page";
            }
        });
        var (client, app) = await StartAsync(config, host =>
        {
            host.MapGet("/ordered", async (HttpContext http, IDomainDataCache cache) =>
                await cache.GetOrSetAsync<string>(http, _ => Task.FromResult(
                    string.Join("/", http.Request.Query["sort"].ToArray()) + ":" + http.Request.Query["page"])))
                .CacheOutputWithDomain("catalog");
        });
        await using var lifetime = app;
        using var httpClient = client;

        async Task CheckAsync(string query, string expected, string status)
        {
            using var response = await httpClient.GetAsync("/ordered?" + query, TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();
            (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be(expected);
            response.Headers.GetValues("X-CacheOrchestrator").Single().Should().Contain("oc=" + status);
        }

        await CheckAsync("sort=name&sort=date&page=1", "name/date:1", "miss");
        await CheckAsync("page=1&sort=name&sort=date&utm_source=x&utm_source=y", "name/date:1", "hit");
        await CheckAsync("sort=date&sort=name&page=1", "date/name:1", "miss");
        await CheckAsync("sort=name&sort=date&page=2", "name/date:2", "miss");
        await CheckAsync("sort=name%2Cdate&page=1", "name,date:1", "miss");
        await CheckAsync("sort=name&sort=&page=1", "name/:1", "miss");
        await CheckAsync("sort=&sort=name&page=1", "/name:1", "miss");
        await CheckAsync("sort=b%26c&sort=a&page=2&page=1", "b&c/a:2,1", "miss");
        await CheckAsync("page=2&sort=b%26c&page=1&sort=a", "b&c/a:2,1", "hit");
        await CheckAsync("sort=b%26c&sort=a&page=1&page=2", "b&c/a:1,2", "miss");
        await CheckAsync("sort=name&sort=date&page=1", "name/date:1", "hit");
    }

    private static Dictionary<string, string?> DefaultsOnlyConfig(Action<Dictionary<string, string?>>? extra = null)
    {
        Dictionary<string, string?> d = new()
        {
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:EmitDiagnosticsHeaders"] = "true",
            ["Cache:DomainDefaults:Version"] = "v1",
            ["Cache:DomainDefaults:ClientCache:Cacheability"] = "Public",
            ["Cache:DomainDefaults:ClientCache:TtlSeconds"] = "60",
            ["Cache:DomainDefaults:ClientCache:TtlMinSeconds"] = "60",
            ["Cache:DomainDefaults:OutputCache:TtlSeconds"] = "120",
            ["Cache:DomainDefaults:DataCache:TtlSeconds"] = "300",
        };
        extra?.Invoke(d);
        return d;
    }

    private static async Task<(HttpResponseMessage Res, string CacheOrchestratorHeader, string Body)> SendAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        Dictionary<string, string>? headers = null)
    {
        using HttpRequestMessage req = new(method, url);
        if (headers is not null)
        {
            foreach (KeyValuePair<string, string> h in headers)
                req.Headers.TryAddWithoutValidation(h.Key, h.Value);
        }

        HttpResponseMessage res = await client.SendAsync(req, TestContext.Current.CancellationToken);
        string body = method == HttpMethod.Head
            ? string.Empty
            : await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        string xCache = res.Headers.TryGetValues("X-CacheOrchestrator", out IEnumerable<string>? values)
            ? string.Join(",", values)
            : string.Empty;
        return (res, xCache, body);
    }

    private static Task<(HttpResponseMessage Res, string CacheOrchestratorHeader, string Body)> GetAsync(
        HttpClient client,
        string url,
        Dictionary<string, string>? headers = null)
        => SendAsync(client, HttpMethod.Get, url, headers);

    private static string? ETag(HttpResponseMessage res) =>
        res.Headers.ETag?.Tag
        ?? (res.Headers.TryGetValues("ETag", out IEnumerable<string>? v) ? v.FirstOrDefault() : null);

    private static string CacheControl(HttpResponseMessage res) =>
        res.Headers.TryGetValues("Cache-Control", out IEnumerable<string>? v)
            ? string.Join(",", v)
            : string.Empty;

    [Theory]
    [InlineData("GET", "Version", true)]
    [InlineData("GET", "Resource", true)]
    [InlineData("GET", "None", true)]
    [InlineData("HEAD", "Version", true)]
    [InlineData("HEAD", "Resource", true)]
    [InlineData("GET", "Version", false)]
    public async Task RevisionContract_DoesNotRevalidateChangedContentWithDomainETag(
        string method, string mode, bool output)
    {
        string? revision = "v1";
        int calls = 0;
        var config = BaseConfig("catalog", d =>
        {
            d["Cache:Domains:catalog:OutputCache:ETagMode"] = mode;
            d["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString();
        });
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/control/{id}", () => "old").CacheOutputWithDomain("catalog", "id", "items");
            a.MapMethods("/items/{id}", ["GET", "HEAD"], (HttpContext http) =>
            {
                calls++;
                if (revision == "custom")
                    http.Response.Headers.ETag = "\"app-tag\"";
                return Results.Text(revision ?? "missing");
            }).CacheOutputWithDomain("catalog", "id", "items")
                .WithCacheIdentity(["GET", "HEAD"], "row");
        }, configureServices: services => services.AddEntityRevisionContract("row",
            (_, _) => ValueTask.FromResult<string?>(revision)));
        await using var host = app;
        using var httpClient = client;

        async Task ReadAsync(string? current, string? validator = null)
        {
            revision = current;
            var (response, _, body) = await SendAsync(client, new HttpMethod(method), "/items/1",
                validator is null ? null : new() { ["If-None-Match"] = validator });
            using (response)
            {
                response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
                ETag(response).Should().Be(current == "custom" ? "\"app-tag\"" : null);
                if (method == "GET")
                    body.Should().Be(current ?? "missing");
            }
        }

        using var control = await client.GetAsync("/control/1", TestContext.Current.CancellationToken);
        control.EnsureSuccessStatusCode();
        if (mode != "None")
            ETag(control).Should().NotBeNull();
        await ReadAsync("v1");
        await ReadAsync("v2");
        await ReadAsync("v2", ETag(control) ?? "\"old\"");
        if (method == "GET")
            calls.Should().Be(output ? 2 : 3);
        await ReadAsync(null);
        await ReadAsync("custom");
    }

    private sealed class ReservedNameContributor(string name) : ICacheVaryContributor
    {
        public void Contribute(CacheVaryContext context, ICacheVaryBuilder builder) =>
            builder.AddValue(name, context.HttpContext.Request.Headers["X-View"].ToString());
    }

    [Theory]
    [InlineData("cache-policy")]
    [InlineData("Cache-Policy")]
    [InlineData("cache-domain")]
    [InlineData("CACHE-DOMAIN")]
    [InlineData("data-version")]
    [InlineData("Data-Version")]
    public async Task ReservedVaryName_PreservesBothApplicationAndBuiltInDimensions(string name)
    {
        var source = new ReloadableMemoryConfigurationSource(new Dictionary<string, string?>());
        var config = BaseConfig("catalog");
        foreach (var item in BaseConfig("other"))
            config[item.Key] = item.Value;

        int calls = 0;
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/reserved", () => $"response-{Interlocked.Increment(ref calls)}")
                .CacheOutputWithDomain(http => http.Request.Headers["X-Domain"].ToString());
        }, varyContributor: new ReservedNameContributor(name), overrides: source);
        await using var host = app;
        using var httpClient = client;

        string domain = "catalog";
        async Task AssertReadAsync(string view, string status, string expected)
        {
            var (response, diagnostic, body) = await GetAsync(client, "/reserved",
                new() { ["X-Domain"] = domain, ["X-View"] = view });
            using (response)
            {
                response.EnsureSuccessStatusCode();
                diagnostic.Should().Contain(status);
                body.Should().Be(expected);
            }
        }

        await AssertReadAsync("a", "oc=miss", "response-1");
        await AssertReadAsync("b", "oc=miss", "response-2");
        await AssertReadAsync("a", "oc=hit", "response-1");

        // Change just the built-in dimension. Anonymous requests have no Authorization material.
        switch (name.ToLowerInvariant())
        {
            case "cache-policy":
                source.Provider!.SetAndReload("Cache:Domains:catalog:AuthVaryIncludeAuthorizationHash", "false");
                break;
            case "cache-domain":
                domain = "other";
                break;
            case "data-version":
                source.Provider!.SetAndReload("Cache:Domains:catalog:Version", "v2");
                break;
        }

        await AssertReadAsync("a", "oc=miss", "response-3");
        await AssertReadAsync("a", "oc=hit", "response-3");
    }

    [Theory]
    [InlineData("Cache-Control", "no-store")]
    [InlineData("Authorization", "Bearer test")]
    public async Task Bypass_StillProvidesDetailAndCollectionIdentity(string header, string value)
    {
        var (client, app) = await StartAsync(BaseConfig("catalog"), a =>
        {
            a.MapGet("/products/{id}", (HttpContext http, IDomainDataCache cache, FactoryCounter calls) =>
                cache.GetOrSetEntityAsync<string>(http, _ =>
                {
                    calls.Increment();
                    return Task.FromResult<string?>("detail");
                })).CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "products");
            a.MapGet("/products", (HttpContext http, IDomainDataCache cache, FactoryCounter calls) =>
                cache.GetOrSetEntitySetAsync<int>(http, _ =>
                {
                    calls.Increment();
                    return Task.FromResult(EntitySet.Create(new[] { 1 }, id => id));
                })).CacheOutputWithDomain("catalog", entityKind: "products");
        });
        await using var host = app;
        using var httpClient = client;
        foreach (string path in new[] { "/products/1", "/products" })
        {
            var (response, diagnostic, _) = await GetAsync(client, path, new() { [header] = value });
            response.EnsureSuccessStatusCode();
            diagnostic.Should().Contain("oc=bypass").And.Contain("dc=bypass");
            CacheControl(response).Should().Contain("no-store");
            var (_, next, _) = await GetAsync(client, path);
            next.Should().Contain("oc=miss").And.Contain("dc=miss");
        }
        app.Services.GetRequiredService<FactoryCounter>().Count.Should().Be(4);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisableDataCacheDuringRequest_UsesPinnedOptionsUntilNextRequest(bool entity)
    {
        var source = new ReloadableMemoryConfigurationSource(new Dictionary<string, string?>());
        var config = BaseConfig("catalog", d => d["Cache:Domains:catalog:OutputCache:Enabled"] = "false");
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/products/{id}", async (HttpContext http, IDomainDataCache cache) =>
            {
                source.Provider!.SetAndReload("Cache:Domains:catalog:DataCache:Enabled", "false");
                return entity
                    ? await cache.GetOrSetEntityAsync<string>(http, _ => Task.FromResult<string?>("value"))
                    : await cache.GetOrSetAsync(http, _ => Task.FromResult("value"));
            }).CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "products");
        }, overrides: source);
        await using var host = app;
        using var httpClient = client;
        var (_, first, body) = await GetAsync(client, "/products/1");
        body.Should().Be("value");
        first.Should().Contain("dc=miss");
        var (_, second, _) = await GetAsync(client, "/products/1");
        second.Should().Contain("dc=off");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitDataDomain_DoesNotChangeOutputStatusPolicy(bool cacheNotFound)
    {
        var config = BaseConfig("catalog", d =>
        {
            d["Cache:Domains:other:Version"] = "1";
            d["Cache:Domains:catalog:OutputCache:CacheableStatusCodes:0"] = cacheNotFound ? "404" : "200";
            d["Cache:Domains:other:OutputCache:CacheableStatusCodes:0"] = cacheNotFound ? "200" : "404";
        });
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/mixed", async (HttpContext http, IDomainDataCache cache) =>
            {
                await cache.GetOrSetAsync(http, "other", _ => Task.FromResult("value"));
                return Results.Text("missing", statusCode: 404);
            }).CacheOutputWithDomain("catalog");
        });
        await using var host = app;
        using var httpClient = client;
        await GetAsync(client, "/mixed");
        var (_, second, _) = await GetAsync(client, "/mixed");
        second.Should().Contain("domain=catalog").And.Contain(cacheNotFound ? "oc=hit" : "oc=miss");
    }

    [Theory]
    [InlineData("Private")]
    [InlineData("NoStore")]
    public async Task ClientPolicyAlone_DoesNotDisableOutputCache(string cacheability)
    {
        var config = BaseConfig("catalog", d => d["Cache:Domains:catalog:ClientCache:Cacheability"] = cacheability);
        var (client, app) = await StartAsync(config, a =>
            a.MapGet("/item", () => "sample").CacheOutputWithDomain("catalog"));
        await using var host = app;
        using var http = client;

        var (first, _, _) = await GetAsync(client, "/item");
        var (second, diagnostic, _) = await GetAsync(client, "/item");
        string directive = cacheability == "Private" ? "private" : "no-store";
        CacheControl(first).Should().Contain(directive);
        CacheControl(second).Should().Contain(directive);
        diagnostic.Should().Contain("oc=hit");
    }

    [Theory]
    [InlineData("/items/{id:int}", "004", "4", true)]
    [InlineData("/items/{id:long:min(1)}", "004294967296", "4294967296", true)]
    [InlineData("/items/{id}", "004", "4", false)]
    [InlineData("/items/{id:length(1,3)}", "004", "4", false)]
    public async Task EntityRoute_OnlyIntegerConstraintsShareTagsAndData(
        string route, string alias, string canonical, bool numeric)
    {
        var (client, app) = await StartAsync(BaseConfig("catalog"), a =>
            a.MapGet(route, (HttpContext http, IDomainDataCache cache) =>
                cache.GetOrSetEntityAsync<string>(http, _ => Task.FromResult<string?>("item")))
                .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "items"));
        await using var host = app;
        using var httpClient = client;
        await GetAsync(client, $"/items/{alias}");
        var (_, first, _) = await GetAsync(client, $"/items/{canonical}");
        first.Should().Contain("oc=miss").And.Contain(numeric ? "dc=hit" : "dc=miss");
        await app.Services.GetRequiredService<ICacheOrchestratorInvalidator>()
            .InvalidateEntityAsync("catalog", "items", long.Parse(canonical, System.Globalization.CultureInfo.InvariantCulture),
                TestContext.Current.CancellationToken);
        var (_, after, _) = await GetAsync(client, $"/items/{alias}");
        after.Should().Contain(numeric ? "oc=miss" : "oc=hit");
        if (numeric)
            after.Should().Contain("dc=miss");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Auto")]
    public async Task AutoETag_BelongsToTheStoredResponse(string? mode)
    {
        var config = BaseConfig("catalog");
        if (mode is not null)
            config["Cache:Domains:catalog:OutputCache:ETagMode"] = mode;
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/summary", () => "summary").CacheOutputWithDomain("catalog");
            a.MapGet("/items", () => "all").CacheOutputWithDomain("catalog", "items");
            a.MapGet("/items/{id:int}", () => "item").CacheOutputWithDomain("catalog", "id", "items");
        });
        await using var host = app;
        using var httpClient = client;

        HashSet<string> tags = [];
        foreach (string path in new[] { "/summary", "/items", "/items/4" })
        {
            var (miss, missInfo, _) = await GetAsync(client, path);
            var (hit, hitInfo, _) = await GetAsync(client, path);
            missInfo.Should().Contain("oc=miss").And.NotContain("filled=");
            hitInfo.Should().Contain("oc=hit").And.Contain("filled=");
            string tag = miss.Headers.ETag!.ToString();
            hit.Headers.ETag!.ToString().Should().Be(tag);
            tags.Add(tag).Should().BeTrue();

            var (conditional, _, _) = await GetAsync(client, path, new() { ["If-None-Match"] = tag });
            conditional.StatusCode.Should().Be(System.Net.HttpStatusCode.NotModified);
        }
    }

    [Theory]
    [InlineData("invalidate")]
    [InlineData("expire")]
    [InlineData("version")]
    [InlineData("instance")]
    public async Task AutoETag_FromAnEarlierResponse_NeverConfirmsNewContent(string change)
    {
        string value = "old";
        var config = BaseConfig("catalog", d =>
        {
            if (change == "expire")
                d["Cache:Domains:catalog:OutputCache:TtlSeconds"] = "1";
        });
        void Map(WebApplication a) =>
            a.MapGet("/items/{id:int}", () => value).CacheOutputWithDomain("catalog", "id", "items");
        var (client, app) = await StartAsync(config, Map);
        var (otherClient, other) = await StartAsync(config, Map);
        await using var host = app;
        await using var otherHost = other;
        using var httpClient = client;
        using var otherHttpClient = otherClient;

        var (first, _, _) = await GetAsync(client, "/items/4");
        Dictionary<string, string> validator = new() { ["If-None-Match"] = first.Headers.ETag!.ToString() };
        value = "new";
        HttpClient target = client;
        if (change == "invalidate")
        {
            await app.Services.GetRequiredService<ICacheOrchestratorInvalidator>()
                .InvalidateEntityAsync("catalog", "items", 4, TestContext.Current.CancellationToken);
        }
        else if (change == "expire")
        {
            await Task.Delay(1500, TestContext.Current.CancellationToken);
        }
        else if (change == "version")
        {
            await app.Services.GetRequiredService<CacheOrchestrator.Admin.ICacheOrchestratorManagement>()
                .SetVersionAsync("catalog", new() { Version = "v2" }, TestContext.Current.CancellationToken);
        }
        else
        {
            target = otherClient;
        }

        for (int i = 0; i < 2; i++)
        {
            var (response, _, body) = await GetAsync(target, "/items/4", validator);
            response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
            body.Should().Be("new");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionChange_ClearsThePreviousGeneration_SoRestoringItIsNotStale(bool remote)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        string value = "old";
        var (client, app) = await StartAsync(BaseConfig("catalog"), a =>
        {
            a.MapGet("/response", () => value).CacheOutputWithDomain("catalog");
            a.MapGet("/data", (HttpContext http, IDomainDataCache cache) =>
                cache.GetOrSetAsync(http, _ => Task.FromResult(value))).CacheOutputWithDomain("catalog");
        });
        await using var host = app;
        using var httpClient = client;
        async Task SetVersionAsync(string version)
        {
            if (!remote)
            {
                var result = await app.Services.GetRequiredService<CacheOrchestrator.Admin.ICacheOrchestratorManagement>()
                    .SetVersionAsync("catalog", new() { Version = version }, token);
                result.LocalInvalidationErrors.Should().BeEmpty();
                return;
            }
            var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CacheOrchestratorOptions>>();
            var applied = await app.Services.GetRequiredService<CacheOrchestrator.Cluster.IClusterCommandHandler>()
                .ApplyLocalAsync(new CacheOrchestrator.Cluster.VersionBumpCommand
                {
                    CommandId = Guid.NewGuid(),
                    OriginInstanceId = "other",
                    Namespace = options.Value.Namespace ?? "",
                    TimestampUtc = DateTimeOffset.UtcNow,
                    Domain = "catalog",
                    Version = version
                }, token);
            applied.Status.Should().Be(CacheOrchestrator.Cluster.ClusterCommandStatus.Applied);
        }

        foreach (string path in new[] { "/response", "/data" })
            (await client.GetStringAsync(path, token)).Should().Contain("old");
        value = "new";
        await SetVersionAsync("v2");
        await SetVersionAsync("v1");

        foreach (string path in new[] { "/response", "/data" })
            (await client.GetStringAsync(path, token)).Should().Contain("new", path);

        // Setting the current version again is not a change and keeps the entries.
        value = "ignored";
        await SetVersionAsync("v1");
        foreach (string path in new[] { "/response", "/data" })
            (await client.GetStringAsync(path, token)).Should().Contain("new", path);
    }

    [Fact]
    public async Task AutoETag_KeepsTheEndpointValue_AndIsAbsentWithoutOutputCache()
    {
        var config = BaseConfig("catalog");
        config["Cache:Domains:direct:OutputCache:Enabled"] = "false";
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/custom", (HttpContext http) =>
            {
                http.Response.Headers.ETag = "\"row-7\"";
                return "custom";
            }).CacheOutputWithDomain("catalog");
            a.MapGet("/direct", () => "direct").CacheOutputWithDomain("direct");
        });
        await using var host = app;
        using var httpClient = client;

        for (int i = 0; i < 2; i++)
        {
            var (custom, _, _) = await GetAsync(client, "/custom");
            ETag(custom).Should().Be("\"row-7\"");
            var (direct, _, _) = await GetAsync(client, "/direct");
            ETag(direct).Should().BeNull();
        }
    }

    [Fact]
    public async Task MutableProduct_ConditionalGetAfterRefresh_ReturnsUpdatedBody()
    {
        var config = BaseConfig("catalog");
        string value = "old";
        var (client, app) = await StartAsync(config, a =>
            a.MapGet("/items/{id:int}", () => value)
                .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "items"));
        await using var host = app;
        using var httpClient = client;
        var (original, _, _) = await GetAsync(client, "/items/4");
        string validator = original.Headers.ETag!.ToString();
        value = "new";
        await app.Services.GetRequiredService<ICacheOrchestratorInvalidator>()
            .InvalidateEntityAsync("catalog", "items", 4, TestContext.Current.CancellationToken);
        await GetAsync(client, "/items/4");
        var (response, diagnostic, body) = await GetAsync(client, "/items/4", new() { ["If-None-Match"] = validator });
        response.EnsureSuccessStatusCode();
        body.Should().Be("new");
        diagnostic.Should().Contain("oc=hit");
    }

    [Theory]
    [InlineData("Abc", "abc")]
    [InlineData("abc", "Abc")]
    public async Task EntityId_CaseVariants_HaveIndependentResponsesAndEvictions(string firstId, string secondId)
    {
        var (client, app) = await StartAsync(BaseConfig("catalog"), a =>
        {
            a.MapGet("/items/{id}", async (HttpContext http, string id, IDomainDataCache cache, FactoryCounter calls) =>
                await cache.GetOrSetEntityAsync<string>(http, _ =>
                {
                    calls.Increment();
                    return Task.FromResult<string?>(id);
                }, http.RequestAborted))
                .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "items");
        });
        await using var host = app;
        using var httpClient = client;

        var (_, first, firstBody) = await GetAsync(client, "/items/" + firstId);
        var (_, second, secondBody) = await GetAsync(client, "/items/" + secondId);
        firstBody.Should().Be(firstId);
        secondBody.Should().Be(secondId);
        first.Should().Contain("oc=miss").And.Contain("dc=miss");
        second.Should().Contain("oc=miss").And.Contain("dc=miss");

        var invalidator = app.Services.GetRequiredService<ICacheOrchestratorInvalidator>();
        var result = await invalidator.InvalidateEntityAsync("catalog", "items", firstId, TestContext.Current.CancellationToken);
        result.Succeeded.Should().BeTrue();
        var (_, retained, retainedBody) = await GetAsync(client, "/items/" + secondId);
        var (_, refreshed, refreshedBody) = await GetAsync(client, "/items/" + firstId);
        retained.Should().Contain("oc=hit");
        retainedBody.Should().Be(secondId);
        refreshed.Should().Contain("oc=miss").And.Contain("dc=miss");
        refreshedBody.Should().Be(firstId);
        app.Services.GetRequiredService<FactoryCounter>().Count.Should().Be(3);
    }

    private sealed class TestHeaderContributor : ICacheVaryContributor
    {
        public void Contribute(CacheVaryContext context, ICacheVaryBuilder builder)
        {
            builder.AddHeader("X-View");
            builder.AddHeader("Cookie");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndpointVary_ContributorPartitionsBothServerCaches(bool output)
    {
        int calls = 0;
        var config = BaseConfig("catalog", d => d["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString());
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/view", (HttpContext http, IDomainDataCache cache) =>
            {
                http.Response.Headers.Vary = "X-View";
                return cache.GetOrSetAsync(http, _ => Task.FromResult($"response-{++calls}"));
            }).CacheOutputWithDomain("catalog");
        }, varyContributor: new TestHeaderContributor());
        await using var host = app;
        using var httpClient = client;
        foreach (int view in new[] { 1, 2, 1, 2 })
        {
            var (response, diagnostic, body) = await GetAsync(client, "/view", new() { ["X-View"] = $"view-{view}" });
            using (response)
            {
                body.Should().Be($"response-{view}");
                if (calls == 2 && view == 1)
                    diagnostic.Should().Contain(output ? "oc=hit" : "dc=hit");
            }
        }
        calls.Should().Be(2);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OutputOff_AdvertisesResponseVaryIndependentlyOfStorage(bool emit, bool sendLanguage)
    {
        var config = BaseConfig("catalog", d =>
        {
            d["Cache:Domains:catalog:OutputCache:Enabled"] = "false";
            d["Cache:Domains:catalog:VaryByAcceptLanguage"] = "true";
            d["Cache:Domains:catalog:EmitResponseVary"] = emit.ToString();
        });
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/view", (HttpContext http) =>
            {
                http.Response.Headers.Vary = "Origin, accept";
                return Results.Text("content");
            }).CacheOutputWithDomain("catalog");
        }, varyContributor: new TestHeaderContributor());
        await using var host = app;
        using var httpClient = client;

        var (response, diagnostic, _) = await GetAsync(client, "/view",
            sendLanguage ? new Dictionary<string, string> { ["Accept-Language"] = "sl" } : null);
        diagnostic.Should().Contain("oc=off");
        response.Headers.Vary.Should().BeEquivalentTo(emit
            ? new[] { "Origin", "accept", "Accept-Encoding", "Accept-Language", "X-View" }
            : new[] { "Origin", "accept" });
    }

    // =========================================================================
    // A1 — OC TTL expires → output miss; Fusion still hits (factory not re-run)
    // =========================================================================

    [Fact]
    public async Task OutputTtl_Expires_ThenMiss_WhileFusionStillHits()
    {
        string domain = "oc-ttl-" + Guid.NewGuid().ToString("N");
        Dictionary<string, string?> config = BaseConfig(domain, d =>
        {
            d[$"Cache:Domains:{domain}:OutputCache:TtlSeconds"] = "1";
            d[$"Cache:Domains:{domain}:DataCache:TtlSeconds"] = "300";
            d[$"Cache:Domains:{domain}:FusionCache:HardTtlSeconds"] = "3600";
        });

        (HttpClient? client, WebApplication? app) = await StartAsync(config, a =>
        {
            a.MapGet("/x", async (HttpContext http, IDomainDataCache cache, HitCounter hits, FactoryCounter factory) =>
            {
                hits.Increment();
                string value = await cache.GetOrSetAsync(http, _ =>
                {
                    factory.Increment();
                    return Task.FromResult("payload");
                }, http.RequestAborted);
                return Results.Text(value);
            }).CacheOutputWithDomain(domain);
        });

        try
        {
            (HttpResponseMessage r1, string x1, string b1) = await GetAsync(client, "/x");
            r1.IsSuccessStatusCode.Should().BeTrue();
            b1.Should().Be("payload");
            x1.Should().Contain("oc=miss");
            x1.Should().Contain("dc=miss");
            x1.Should().Contain("fa=run");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(1);
            app.Services.GetRequiredService<FactoryCounter>().Count.Should().Be(1);

            // Still within OC TTL → full response from Output Cache (handler not run).
            (HttpResponseMessage r2, string x2, string _) = await GetAsync(client, "/x");
            x2.Should().Contain("oc=hit");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(1);

            await Task.Delay(TimeSpan.FromMilliseconds(1200), TestContext.Current.CancellationToken);

            // OC expired: endpoint runs again, Fusion serves data hit without re-running factory.
            (HttpResponseMessage r3, string x3, string b3) = await GetAsync(client, "/x");
            r3.IsSuccessStatusCode.Should().BeTrue();
            b3.Should().Be("payload");
            x3.Should().Contain("oc=miss");
            x3.Should().Contain("dc=hit");
            x3.Should().NotContain("fa=");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);
            app.Services.GetRequiredService<FactoryCounter>().Count.Should().Be(1,
                "Fusion soft TTL is long; only Output Cache expired");
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A2 — Request Cache-Control: no-store
    // =========================================================================

    [Fact]
    public async Task RequestNoStore_BypassesOutputCache_AndSetsClientNoStore()
    {
        string domain = "oc-ns-" + Guid.NewGuid().ToString("N");
        (HttpClient? client, WebApplication? app) = await StartAsync(BaseConfig(domain), a =>
        {
            a.MapGet("/x", (HitCounter hits) =>
            {
                hits.Increment();
                return Results.Text("body");
            }).CacheOutputWithDomain(domain);
        });

        try
        {
            Dictionary<string, string> noStore = new() { ["Cache-Control"] = "no-store" };

            (HttpResponseMessage r1, string x1, string _) = await GetAsync(client, "/x", noStore);
            r1.IsSuccessStatusCode.Should().BeTrue();
            x1.Should().Contain("oc=bypass");
            x1.Should().Contain("client=no-store");
            CacheControl(r1).Should().Contain("no-store");

            (HttpResponseMessage r2, string x2, string _) = await GetAsync(client, "/x", noStore);
            x2.Should().Contain("oc=bypass");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2,
                "no-store must not store or serve from Output Cache");
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A3 — Default auth / Authorization bypass
    // =========================================================================

    [Fact]
    public async Task AuthorizationHeader_Default_BypassesOutputCache_ClientBlocked()
    {
        string domain = "oc-authz-" + Guid.NewGuid().ToString("N");
        (HttpClient? client, WebApplication? app) = await StartAsync(BaseConfig(domain), a =>
        {
            a.MapGet("/x", (HitCounter hits) =>
            {
                hits.Increment();
                return Results.Text("secret");
            }).CacheOutputWithDomain(domain);
        });

        try
        {
            Dictionary<string, string> auth = new() { ["Authorization"] = "Bearer token-a" };

            (HttpResponseMessage r1, string x1, string _) = await GetAsync(client, "/x", auth);
            r1.IsSuccessStatusCode.Should().BeTrue();
            x1.Should().Contain("oc=bypass");
            x1.Should().Contain("client=blocked");
            CacheControl(r1).Should().Contain("no-store");

            (HttpResponseMessage r2, string x2, string _) = await GetAsync(client, "/x", auth);
            x2.Should().Contain("oc=bypass");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task AuthenticatedUser_Default_BypassesOutputCache()
    {
        string domain = "oc-user-" + Guid.NewGuid().ToString("N");
        (HttpClient? client, WebApplication? app) = await StartAsync(
            BaseConfig(domain),
            a =>
            {
                a.MapGet("/x", (HitCounter hits) =>
                {
                    hits.Increment();
                    return Results.Text("me");
                }).CacheOutputWithDomain(domain);
            },
            attachTestUserMiddleware: true);

        try
        {
            Dictionary<string, string> headers = new() { ["X-Test-User"] = "alice" };

            (HttpResponseMessage r1, string x1, string _) = await GetAsync(client, "/x", headers);
            x1.Should().Contain("oc=bypass");
            x1.Should().Contain("client=blocked");

            await GetAsync(client, "/x", headers);
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A4 — AuthBypassMode Never + VaryOutputCacheByUser true
    // =========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Required_claims_partition_both_layers_or_skip_them(bool outputEnabled)
    {
        const string domain = "accounts";
        var config = BaseConfig(domain, d =>
        {
            d["Cache:Domains:accounts:OutputCache:Enabled"] = outputEnabled.ToString();
            d["Cache:Domains:accounts:AuthBypassMode"] = "Never";
            d["Cache:Domains:accounts:RequireAllAuthClaims"] = "true";
            d["Cache:Domains:accounts:VaryByAuthClaims:0"] = "tenant";
            d["Cache:Domains:accounts:VaryByAuthClaims:1"] = "sub";
            d["Cache:Domains:accounts:DataCacheRespectAuthBypass"] = "false";
        });
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/account", async (HttpContext http, IDomainDataCache cache, FactoryCounter counter) =>
            {
                string payload = await cache.GetOrSetAsync(http, _ =>
                {
                    counter.Increment();
                    return Task.FromResult(counter.Count.ToString());
                }, http.RequestAborted);
                return Results.Text(payload);
            }).CacheOutputWithDomain(domain);
        }, attachTestUserMiddleware: true);
        await using var lifetime = app;
        using var requests = client;
        Dictionary<string, string> headers = new() { ["X-Test-User"] = "same", ["X-Test-Tenant"] = "A" };
        (await GetAsync(client, "/account", headers)).Body.Should().Be("1");
        (await GetAsync(client, "/account", headers)).Body.Should().Be("2");
        headers["X-Test-Subject"] = "one";
        (await GetAsync(client, "/account", headers)).Body.Should().Be("3");
        var (response, diagnostics, body) = await GetAsync(client, "/account", headers);
        body.Should().Be("3");
        diagnostics.Should().Contain(outputEnabled ? "oc=hit" : "dc=hit");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.ETag.Should().BeNull();
        headers["X-Test-Subject"] = "two";
        (await GetAsync(client, "/account", headers)).Body.Should().Be("4");
        headers["X-Test-Tenant"] = "B";
        (await GetAsync(client, "/account", headers)).Body.Should().Be("5");
    }

    [Fact]
    public async Task AuthAllowed_VaryByUser_PartitionsOutputCachePerUser()
    {
        // Prefer Authorization-header identity (hashed vary key). Cookie-style principals are
        // covered by AuthenticatedUser_* defaults; here we need stable OC storage + partition.
        string domain = "oc-varyu-" + Guid.NewGuid().ToString("N");
        Dictionary<string, string?> config = BaseConfig(domain, d =>
        {
            d[$"Cache:Domains:{domain}:AuthBypassMode"] = "Never";
            d[$"Cache:Domains:{domain}:VaryOutputCacheByUser"] = "true";
            d[$"Cache:Domains:{domain}:ClientCache:Cacheability"] = "Private";
        });

        (HttpClient? client, WebApplication? app) = await StartAsync(config, a =>
        {
            a.MapGet("/x", (HttpContext http, HitCounter hits) =>
            {
                hits.Increment();
                string auth = http.Request.Headers.Authorization.ToString();
                string who = auth.Contains("alice", StringComparison.Ordinal) ? "alice" : "bob";
                return Results.Text("hello-" + who);
            }).CacheOutputWithDomain(domain);
        });

        try
        {
            Dictionary<string, string> alice = new() { ["Authorization"] = "Bearer alice-token" };
            Dictionary<string, string> bob = new() { ["Authorization"] = "Bearer bob-token" };

            (HttpResponseMessage a1, string xa1, string ba1) = await GetAsync(client, "/x", alice);
            ba1.Should().Be("hello-alice");
            xa1.Should().Contain("oc=miss");

            (HttpResponseMessage a2, string xa2, string ba2) = await GetAsync(client, "/x", alice);
            ba2.Should().Be("hello-alice");
            xa2.Should().Contain("oc=hit");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(1);

            (HttpResponseMessage b1, string xb1, string bb1) = await GetAsync(client, "/x", bob);
            bb1.Should().Be("hello-bob");
            xb1.Should().Contain("oc=miss", "Bob must not receive Alice's OC entry");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);

            (HttpResponseMessage b2, string xb2, string _) = await GetAsync(client, "/x", bob);
            xb2.Should().Contain("oc=hit");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A5 — AuthBypassMode Never + VaryOutputCacheByUser false (shared OC)
    // =========================================================================

    [Fact]
    public async Task AuthAllowed_VaryByUserFalse_SharesOutputCacheAcrossApiKeys()
    {
        string domain = "oc-shared-" + Guid.NewGuid().ToString("N");
        Dictionary<string, string?> config = BaseConfig(domain, d =>
        {
            d[$"Cache:Domains:{domain}:AuthBypassMode"] = "Never";
            d[$"Cache:Domains:{domain}:VaryOutputCacheByUser"] = "false";
        });

        (HttpClient? client, WebApplication? app) = await StartAsync(config, a =>
        {
            a.MapGet("/x", (HitCounter hits) =>
            {
                hits.Increment();
                return Results.Text("public-map-tile");
            }).CacheOutputWithDomain(domain);
        });

        try
        {
            Dictionary<string, string> keyA = new() { ["Authorization"] = "Bearer key-aaa" };
            Dictionary<string, string> keyB = new() { ["Authorization"] = "Bearer key-bbb" };

            (HttpResponseMessage r1, string x1, string b1) = await GetAsync(client, "/x", keyA);
            b1.Should().Be("public-map-tile");
            x1.Should().Contain("oc=miss");

            (HttpResponseMessage r2, string x2, string b2) = await GetAsync(client, "/x", keyB);
            b2.Should().Be("public-map-tile");
            x2.Should().Contain("oc=hit", "same body for all API keys when VaryOutputCacheByUser is false");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(1);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A6 — ETag modes
    // =========================================================================

    [Fact]
    public async Task ETagMode_Version_SameETagAcrossPaths_ResourceDiffers_NoneOmits()
    {
        string domainVer = "oc-etag-v-" + Guid.NewGuid().ToString("N");
        string domainRes = "oc-etag-r-" + Guid.NewGuid().ToString("N");
        string domainNone = "oc-etag-n-" + Guid.NewGuid().ToString("N");

        Dictionary<string, string?> config = new()
        {
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:EmitDiagnosticsHeaders"] = "true",
        };

        void Domain(string name, string etagMode)
        {
            config[$"Cache:Domains:{name}:Version"] = "gen-1";
            config[$"Cache:Domains:{name}:OutputCache:ETagMode"] = etagMode;
            config[$"Cache:Domains:{name}:ClientCache:Cacheability"] = "Public";
            config[$"Cache:Domains:{name}:ClientCache:TtlSeconds"] = "60";
            config[$"Cache:Domains:{name}:ClientCache:TtlMinSeconds"] = "60";
            config[$"Cache:Domains:{name}:OutputCache:TtlSeconds"] = "120";
        }

        Domain(domainVer, "Version");
        Domain(domainRes, "Resource");
        Domain(domainNone, "None");

        (HttpClient? client, WebApplication? app) = await StartAsync(config, a =>
        {
            a.MapGet("/ver/{id}", (string id) => Results.Text("v-" + id))
                .CacheOutputWithDomain(domainVer);
            a.MapGet("/res/{id}", (string id) => Results.Text("r-" + id))
                .CacheOutputWithDomain(domainRes, resourceRouteKey: "id", entityKind: "items");
            a.MapGet("/none", () => Results.Text("n"))
                .CacheOutputWithDomain(domainNone);
        });

        try
        {
            (HttpResponseMessage v1, _, _) = await GetAsync(client, "/ver/1");
            (HttpResponseMessage v2, _, _) = await GetAsync(client, "/ver/2");
            string? etagV1 = ETag(v1);
            string? etagV2 = ETag(v2);
            etagV1.Should().NotBeNullOrWhiteSpace();
            etagV2.Should().Be(etagV1, "ETagMode.Version is a domain generation stamp");

            (HttpResponseMessage r1, _, _) = await GetAsync(client, "/res/1");
            (HttpResponseMessage r2, _, _) = await GetAsync(client, "/res/2");
            string? etagR1 = ETag(r1);
            string? etagR2 = ETag(r2);
            etagR1.Should().NotBeNullOrWhiteSpace();
            etagR2.Should().NotBe(etagR1, "ETagMode.Resource must differ per resource id");

            (HttpResponseMessage n1, _, _) = await GetAsync(client, "/none");
            ETag(n1).Should().BeNullOrEmpty("ETagMode.None must omit ETag");
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A7 — Non-cacheable status (500) is not stored
    // =========================================================================

    [Fact]
    public async Task Status500_IsNotStoredInOutputCache()
    {
        string domain = "oc-500-" + Guid.NewGuid().ToString("N");
        int[] phase = [0];

        (HttpClient? client, WebApplication? app) = await StartAsync(BaseConfig(domain), a =>
        {
            a.MapGet("/x", (HitCounter hits) =>
            {
                hits.Increment();
                int n = Interlocked.Increment(ref phase[0]);
                if (n == 1)
                    return Results.Text("fail", statusCode: StatusCodes.Status500InternalServerError);
                return Results.Text("ok");
            }).CacheOutputWithDomain(domain);
        });

        try
        {
            (HttpResponseMessage r1, string x1, string b1) = await GetAsync(client, "/x");
            r1.StatusCode.Should().Be(System.Net.HttpStatusCode.InternalServerError);
            b1.Should().Be("fail");
            x1.Should().Contain("oc=miss");

            (HttpResponseMessage r2, string x2, string b2) = await GetAsync(client, "/x");
            r2.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
            b2.Should().Be("ok");
            x2.Should().Contain("oc=miss", "500 response must not be served from Output Cache");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A8 — HEAD cacheable; PUT not
    // =========================================================================

    [Fact]
    public async Task Head_IsOutputCached_PutIsNot()
    {
        string domain = "oc-methods-" + Guid.NewGuid().ToString("N");

        (HttpClient? client, WebApplication? app) = await StartAsync(BaseConfig(domain), a =>
        {
            a.MapMethods("/x", [HttpMethods.Get, HttpMethods.Head], (HitCounter hits) =>
            {
                hits.Increment();
                return Results.Text("head-body");
            }).CacheOutputWithDomain(domain);

            a.MapMethods("/y", [HttpMethods.Put], (HitCounter hits) =>
            {
                hits.Increment();
                return Results.Text("put-body");
            }).CacheOutputWithDomain(domain);
        });

        try
        {
            (HttpResponseMessage h1, string xh1, string _) = await SendAsync(client, HttpMethod.Head, "/x");
            h1.IsSuccessStatusCode.Should().BeTrue();
            // First HEAD may miss; second HEAD should hit without re-running handler.
            (HttpResponseMessage h2, string xh2, string _) = await SendAsync(client, HttpMethod.Head, "/x");
            h2.IsSuccessStatusCode.Should().BeTrue();

            // ASP.NET Output Cache may share GET/HEAD for same resource; assert handler not run twice for pure HEAD pair.
            // If first was miss and second hit: count stays 1.
            int afterHead = app.Services.GetRequiredService<HitCounter>().Count;
            afterHead.Should().BeLessThanOrEqualTo(1);
            if (xh2.Contains("oc=hit", StringComparison.Ordinal))
                afterHead.Should().Be(1);

            // Also warm GET then HEAD when GET is used by the stack.
            await GetAsync(client, "/x");
            int afterGet = app.Services.GetRequiredService<HitCounter>().Count;
            (HttpResponseMessage h3, string xh3, string _) = await SendAsync(client, HttpMethod.Head, "/x");
            h3.IsSuccessStatusCode.Should().BeTrue();
            // After a successful GET store, HEAD should typically hit; handler count must not grow on hit.
            if (xh3.Contains("oc=hit", StringComparison.Ordinal))
                app.Services.GetRequiredService<HitCounter>().Count.Should().Be(afterGet);

            int beforePut = app.Services.GetRequiredService<HitCounter>().Count;
            (HttpResponseMessage p1, string xp1, string _) = await SendAsync(client, HttpMethod.Put, "/y");
            p1.IsSuccessStatusCode.Should().BeTrue();
            (HttpResponseMessage p2, string xp2, string _) = await SendAsync(client, HttpMethod.Put, "/y");
            p2.IsSuccessStatusCode.Should().BeTrue();
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(beforePut + 2,
                "PUT must never be served from Output Cache");
            // X-CacheOrchestrator may be empty when policy skips non-GET/HEAD before registering headers.
            if (!string.IsNullOrEmpty(xp1))
                xp1.Should().NotContain("oc=hit");
            if (!string.IsNullOrEmpty(xp2))
                xp2.Should().NotContain("oc=hit");
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A9 — resourceRouteKey + InvalidateEntityAsync purges OC
    // =========================================================================

    [Fact]
    public async Task ResourceRouteKey_InvalidateEntity_PurgesOnlyThatOutputCacheEntry()
    {
        string domain = "oc-ent-" + Guid.NewGuid().ToString("N");

        (HttpClient? client, WebApplication? app) = await StartAsync(BaseConfig(domain), a =>
        {
            a.MapGet("/p/{id}", (string id, HitCounter hits) =>
            {
                hits.Increment();
                return Results.Text("product-" + id);
            }).CacheOutputWithDomain(domain, resourceRouteKey: "id", entityKind: "items");
        });

        try
        {
            await GetAsync(client, "/p/1");
            await GetAsync(client, "/p/2");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);

            (HttpResponseMessage hit1, string xHit1, string _) = await GetAsync(client, "/p/1");
            xHit1.Should().Contain("oc=hit");
            (HttpResponseMessage hit2, string xHit2, string _) = await GetAsync(client, "/p/2");
            xHit2.Should().Contain("oc=hit");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);

            CacheInvalidationResult inv = await app.Services
                .GetRequiredService<ICacheOrchestratorInvalidator>()
                .InvalidateEntityAsync(domain, "items", "1", TestContext.Current.CancellationToken);
            inv.Succeeded.Should().BeTrue(string.Join("; ", inv.Errors));

            (HttpResponseMessage after1, string xAfter1, string b1) = await GetAsync(client, "/p/1");
            b1.Should().Be("product-1");
            xAfter1.Should().Contain("oc=miss");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(3);

            (HttpResponseMessage after2, string xAfter2, string b2) = await GetAsync(client, "/p/2");
            b2.Should().Be("product-2");
            xAfter2.Should().Contain("oc=hit", "entity invalidate must not purge sibling ids");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(3);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A10 — CacheOutputWithDomainTemplate
    // =========================================================================

    [Fact]
    public async Task DomainTemplate_HostToken_PartitionsByHostAndDomain()
    {
        // tenant-{host} → normalized domain e.g. tenant-shop1-example-com
        Dictionary<string, string?> config = DefaultsOnlyConfig(d =>
        {
            d["Cache:Domains:tenant-shop1-example-com:Version"] = "v1";
            d["Cache:Domains:tenant-shop2-example-com:Version"] = "v1";
        });

        (HttpClient? client, WebApplication? app) = await StartAsync(config, a =>
        {
            a.MapGet("/tiles", (HttpContext http, HitCounter hits) =>
            {
                hits.Increment();
                return Results.Text("tile-for-" + http.Request.Host.Host);
            }).CacheOutputWithDomainTemplate("tenant-{host}");
        });

        try
        {
            Dictionary<string, string> host1 = new() { ["Host"] = "shop1.example.com" };
            Dictionary<string, string> host2 = new() { ["Host"] = "shop2.example.com" };

            (HttpResponseMessage r1, string x1, string b1) = await GetAsync(client, "/tiles", host1);
            b1.Should().Be("tile-for-shop1.example.com");
            x1.Should().Contain("oc=miss");
            x1.Should().Contain("domain=tenant-shop1-example-com");

            (HttpResponseMessage r1b, string x1b, string _) = await GetAsync(client, "/tiles", host1);
            x1b.Should().Contain("oc=hit");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(1);

            (HttpResponseMessage r2, string x2, string b2) = await GetAsync(client, "/tiles", host2);
            b2.Should().Be("tile-for-shop2.example.com");
            x2.Should().Contain("oc=miss");
            x2.Should().Contain("domain=tenant-shop2-example-com");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A11 — CacheOutputWithDomain(func)
    // =========================================================================

    [Fact]
    public async Task DynamicDomainFunc_FromQuery_UsesResolvedDomain()
    {
        Dictionary<string, string?> config = DefaultsOnlyConfig(d =>
        {
            d["Cache:Domains:dyn-acme:Version"] = "v1";
            d["Cache:Domains:dyn-globex:Version"] = "v1";
        });

        (HttpClient? client, WebApplication? app) = await StartAsync(config, a =>
        {
            a.MapGet("/data", (HttpContext http, HitCounter hits) =>
            {
                hits.Increment();
                string tenant = http.Request.Query["tenant"].ToString();
                return Results.Text("data-" + tenant);
            }).CacheOutputWithDomain(http => "dyn-" + http.Request.Query["tenant"].ToString());
        });

        try
        {
            (HttpResponseMessage r1, string x1, string b1) = await GetAsync(client, "/data?tenant=acme");
            b1.Should().Be("data-acme");
            x1.Should().Contain("domain=dyn-acme");
            x1.Should().Contain("oc=miss");

            (HttpResponseMessage r2, string x2, string _) = await GetAsync(client, "/data?tenant=acme");
            x2.Should().Contain("oc=hit");

            (HttpResponseMessage r3, string x3, string b3) = await GetAsync(client, "/data?tenant=globex");
            b3.Should().Be("data-globex");
            x3.Should().Contain("domain=dyn-globex");
            x3.Should().Contain("oc=miss");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    // =========================================================================
    // A12 — Host vary
    // =========================================================================

    [Fact]
    public async Task VaryByHost_DifferentHosts_AreIndependentOutputCacheEntries()
    {
        string domain = "oc-host-" + Guid.NewGuid().ToString("N");

        (HttpClient? client, WebApplication? app) = await StartAsync(BaseConfig(domain), a =>
        {
            a.MapGet("/x", (HttpContext http, HitCounter hits) =>
            {
                hits.Increment();
                return Results.Text("host-" + http.Request.Host.Value);
            }).CacheOutputWithDomain(domain);
        });

        try
        {
            Dictionary<string, string> h1 = new() { ["Host"] = "a.example.com" };
            Dictionary<string, string> h2 = new() { ["Host"] = "b.example.com" };

            (HttpResponseMessage r1, string x1, string b1) = await GetAsync(client, "/x", h1);
            b1.Should().Be("host-a.example.com");
            x1.Should().Contain("oc=miss");

            (HttpResponseMessage r1b, string x1b, string _) = await GetAsync(client, "/x", h1);
            x1b.Should().Contain("oc=hit");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(1);

            (HttpResponseMessage r2, string x2, string b2) = await GetAsync(client, "/x", h2);
            b2.Should().Be("host-b.example.com");
            x2.Should().Contain("oc=miss");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);

            (HttpResponseMessage r2b, string x2b, string _) = await GetAsync(client, "/x", h2);
            x2b.Should().Contain("oc=hit");
            app.Services.GetRequiredService<HitCounter>().Count.Should().Be(2);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PathBase_SeparatesRoutedDataInBothOrders(bool output, bool shopFirst)
    {
        int calls = 0;
        var config = BaseConfig("catalog", c => c["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString());
        var (client, app) = await StartAsync(config, a =>
        {
            a.MapGet("/theme/{id}", (HttpContext http, IDomainDataCache cache) =>
                cache.GetOrSetAsync(http, _ =>
                {
                    calls++;
                    return Task.FromResult(http.Request.PathBase.Value + http.Request.Path.Value!);
                }, http.RequestAborted)).CacheOutputWithDomain("catalog");
        }, pathBase: "/shop");
        await using var lifetime = app;
        using var requests = client;
        string[] paths = ["/shop/theme/ABC", "/theme/ABC"];
        if (!shopFirst)
            Array.Reverse(paths);
        foreach (string path in paths.Concat(paths))
            Assert.Equal(path, await client.GetStringAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(2, calls);
    }
}
