using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Identity;
using CacheOrchestrator.OutputCache;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;
using System.Reflection;

namespace CacheOrchestrator.IntegrationTests.OutputCaching;

public sealed class ControllerIdentityParityTests
{
    public sealed record Query(string Key);

    private sealed class ViewContract : ICacheIdentityContract
    {
        public string Name => "view";

        public ValueTask<CacheIdentityMaterial?> BuildAsync(CacheIdentityContext context, CancellationToken cancellationToken)
        {
            string view = context.HttpContext.Request.Headers["X-View"].ToString();
            return ValueTask.FromResult<CacheIdentityMaterial?>(new CacheIdentityMaterial(
                new Dictionary<string, string> { ["view"] = view }));
        }
    }

    private sealed class Counts
    {
        public int Actions;
        public int Loads;
    }

    private static Task<string> Read(HttpContext http, string value)
    {
        var counts = http.RequestServices.GetRequiredService<Counts>();
        counts.Actions++;
        return http.RequestServices.GetRequiredService<IDomainDataCache>().GetOrSetAsync(http, _ =>
        {
            counts.Loads++;
            return Task.FromResult(value);
        }, http.RequestAborted);
    }

    [CacheDomain("catalog")]
    public abstract class BaseController : ControllerBase
    {
        [HttpGet("/view")]
        [CacheIdentity(new[] { "GET" }, "view")]
        public Task<string> View() => Read(HttpContext, Request.Headers["X-View"].ToString());
    }

    [ContentHashCacheIdentity(new[] { "POST" }, MaxBodyBytes = 32)]
    public sealed class CatalogController : BaseController
    {
        [HttpPost("/search")]
        public Task<string> Search([FromBody] Query input) => Read(HttpContext, input.Key);

        [HttpGet("/unbound")]
        public string Unbound() => (++HttpContext.RequestServices.GetRequiredService<Counts>().Actions).ToString();
    }

    [CacheIdentity(new[] { "get" }, CacheIdentities.Url)]
    public sealed class DuplicateController : BaseController { }

    // Only the requested nested test controller participates in discovery.
    private sealed class ControllerSelection(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(controller.GetTypeInfo());
        }
    }

    private static WebApplication Create(bool mvc, bool output, bool known = true, bool duplicate = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:OutputCache:Provider"] = "InMemory",
            ["Cache:DataCacheInstances:default:Provider"] = "InMemory",
            ["Cache:Domains:catalog:Version"] = "v1",
            ["Cache:Domains:catalog:OutputCache:Enabled"] = output.ToString(),
            ["Cache:Domains:catalog:OutputCache:TtlSeconds"] = "60",
            ["Cache:Domains:catalog:DataCache:TtlSeconds"] = "60",
            ["Cache:Domains:catalog:ClientCache:Cacheability"] = "Public",
            ["Cache:Domains:catalog:ClientCache:TtlSeconds"] = "60"
        });
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
        builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
        if (known)
            builder.Services.AddCacheIdentityContract<ViewContract>();
        builder.Services.AddSingleton<Counts>();
        if (mvc)
            builder.Services.AddControllers().ConfigureApplicationPartManager(parts =>
                parts.FeatureProviders.Add(new ControllerSelection(duplicate ? typeof(DuplicateController) : typeof(CatalogController))));
        var app = builder.Build();
        app.UseRouting();
        app.UseCacheOrchestrator();
        if (mvc)
            app.MapControllers();
        else
        {
            app.MapGet("/view", (Func<HttpContext, Task<string>>)(http => Read(http, http.Request.Headers["X-View"].ToString())))
                .CacheOutputWithDomain("catalog").WithCacheIdentity(["GET"], "view")
                .WithContentHashCacheIdentity(["POST"], 32);
            app.MapPost("/search", (HttpContext http, Query input) => Read(http, input.Key))
                .CacheOutputWithDomain("catalog").WithContentHashCacheIdentity(["POST"], 32);
            app.MapGet("/unbound", (Counts counts) => (++counts.Actions).ToString())
                .CacheOutputWithDomain("catalog").WithContentHashCacheIdentity(["POST"], 32);
        }
        return app;
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public async Task NamedGetAndBoundPost_SeparateVariantsAndReuseOnlyMatchingKeys(bool mvc, bool output, bool post)
    {
        var token = TestContext.Current.CancellationToken;
        await using var app = Create(mvc, output);
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        var counts = app.Services.GetRequiredService<Counts>();
        foreach (string value in new[] { "one", "two", "one", "two" })
        {
            using var request = post
                ? new HttpRequestMessage(HttpMethod.Post, "/search") { Content = JsonContent.Create(new Query(value)) }
                : new HttpRequestMessage(HttpMethod.Get, "/view");
            if (!post)
                request.Headers.Add("X-View", value);
            using var response = await client.SendAsync(request, token);
            Assert.Equal(value, await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(token));
            if (!post && output)
                Assert.True(response.Headers.CacheControl?.NoStore);
        }
        Assert.Equal(2, counts.Loads);
        Assert.Equal(output ? 2 : 4, counts.Actions);
        var view = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText?.TrimStart('/') == "view");
        var metadata = Assert.Single(view.Metadata.OfType<CacheIdentityEndpointMetadata>());
        Assert.True(metadata.IsResolved);
        Assert.Equal(2, metadata.Count);
        Assert.Equal("view", metadata.Bindings["GET"].ContractName);
        Assert.Equal(32, metadata.Bindings["POST"].MaxBodyBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizeBodiesAndUnboundMethods_BypassOutput(bool mvc)
    {
        var token = TestContext.Current.CancellationToken;
        await using var app = Create(mvc, true);
        await app.StartAsync(token);
        using var client = app.GetTestClient();
        var input = new Query(new string('x', 50));
        for (int i = 0; i < 2; i++)
        {
            using var response = await client.PostAsJsonAsync("/search", input, token);
            Assert.Equal(input.Key, await response.Content.ReadAsStringAsync(token));
        }
        Assert.Equal(2, app.Services.GetRequiredService<Counts>().Loads);
        Assert.Equal("3", await client.GetStringAsync("/unbound", token));
        Assert.Equal("4", await client.GetStringAsync("/unbound", token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownContractFailsResolution(bool mvc)
    {
        await using var app = Create(mvc, true, known: false);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
            CacheIdentityEndpointResolver.ResolveAll(app.Services);
        });
        Assert.Contains("Unknown cache identity contract 'view'", ex.Message);
    }

    [Fact]
    public void InheritedActionAndController_CannotBindSameMethodTwice()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Create(true, true, duplicate: true));
        Assert.Contains("Duplicate cache identity binding", ex.Message);
    }
}
