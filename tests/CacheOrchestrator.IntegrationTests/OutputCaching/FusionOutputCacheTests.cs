using CacheOrchestrator.Configuration;
using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.OutputCache;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace CacheOrchestrator.IntegrationTests.OutputCaching;

public class FusionOutputCacheTests
{
    [Fact]
    public async Task InvalidateTagsAsync_RefreshesOnlyTheTaggedResponse()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Cache:OutputCache:Provider"] = "FusionCache";
        builder.Configuration["Cache:DataCacheInstances:default:Provider"] = "InMemory";
        builder.Configuration["Cache:Domains:catalog:DataCache:Enabled"] = "true";
        builder.Configuration["Cache:Domains:catalog:DataCache:TtlSeconds"] = "300";
        builder.Configuration["Cache:Domains:catalog:OutputCache:TtlSeconds"] = "60";
        builder.Configuration["Cache:Domains:catalog:ClientCache:Cacheability"] = "Public";
        builder.Services.AddFusionCache("http-output");
        builder.Services.AddCacheOrchestrator(builder.Configuration,
            options => options.AddFusionCacheOutputCacheBackend("http-output"));

        await using var app = builder.Build();
        app.UseCacheOrchestrator();
        int calls = 0;
        int loads = 0;
        app.MapGet("/products/{id}", async (HttpContext http, string id, IDomainDataCache cache) =>
        {
            int product = await cache.GetOrSetEntityAsync(http,
                token => Task.FromResult(Interlocked.Increment(ref loads)));
            return $"{id}-{product}-{Interlocked.Increment(ref calls)}";
        })
            .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "products");
        await app.StartAsync(cancellationToken);

        app.Services.GetRequiredService<IOutputCacheStore>().GetType().Assembly.GetName().Name
            .Should().Be("ZiggyCreatures.FusionCache.AspNetCore.OutputCaching");
        using var client = app.GetTestClient();
        Task<string> GetProductAsync(int id) => client.GetStringAsync($"/products/{id}", cancellationToken);

        (await GetProductAsync(1)).Should().Be("1-1-1");
        (await GetProductAsync(2)).Should().Be("2-2-2");
        (await GetProductAsync(1)).Should().Be("1-1-1");

        string tag = CacheTags.Entity("catalog", "products", "1");
        // Evict just the response to verify that the next request reuses the cached object.
        await app.Services.GetRequiredService<IOutputCacheStore>().EvictByTagAsync(tag, cancellationToken);
        (await GetProductAsync(1)).Should().Be("1-1-3");
        var invalidator = app.Services.GetRequiredService<ICacheOrchestratorInvalidator>();
        CacheInvalidationResult result = await invalidator.InvalidateTagsAsync([tag], cancellationToken);
        result.Reach.Should().Be(CacheInvalidationReach.LocalOnly, "the named FusionCache has no backplane");

        (await GetProductAsync(2)).Should().Be("2-2-2");
        (await GetProductAsync(1)).Should().Be("1-3-4");
        (await GetProductAsync(1)).Should().Be("1-3-4");
    }
}
