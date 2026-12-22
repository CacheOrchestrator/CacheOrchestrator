using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.OutputCache;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CacheOrchestrator.IntegrationTests.Behavior;

/// <summary>Short and zero server TTLs mean what they say without provider-specific settings.</summary>
public sealed class ShortTtlHttpTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ZeroTtl_StoresNothing(bool hybrid)
    {
        await using WebApplication app = await StartAsync(outputTtl: 0, dataTtl: 0, hybrid);
        using HttpClient client = app.GetTestClient();

        for (int run = 1; run <= 3; run++)
        {
            (string body, string diagnostics) = await ReadAsync(client);
            body.Should().Be("value-" + run);
            diagnostics.Should().Contain("oc=off").And.Contain("dc=off");
        }
    }

    [Fact]
    public async Task TwoSecondTtl_ReturnsNoOldValuesAfterFourSeconds()
    {
        await using WebApplication app = await StartAsync(outputTtl: 0, dataTtl: 2, hybrid: false);
        using HttpClient client = app.GetTestClient();
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        string[] first = new string[20];
        for (int id = 0; id < first.Length; id++)
            first[id] = (await ReadAsync(client, id)).Body;
        (await ReadAsync(client, 0)).Body.Should().Be(first[0]);

        await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
        for (int id = 0; id < first.Length; id++)
            (await ReadAsync(client, id)).Body.Should().NotBe(first[id]);
    }

    private static async Task<WebApplication> StartAsync(int outputTtl, int dataTtl, bool hybrid)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:EmitDiagnosticsHeaders"] = "true",
            ["Cache:Domains:catalog:OutputCache:TtlSeconds"] = outputTtl.ToString(),
            ["Cache:Domains:catalog:DataCache:TtlSeconds"] = dataTtl.ToString(),
        });
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
        if (hybrid)
        {
            builder.Services.AddHybridCache();
            builder.Services.AddCacheOrchestratorHybridCache();
        }
        else
        {
            builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
        }

        WebApplication app = builder.Build();
        app.UseCacheOrchestrator();
        int runs = 0;
        app.MapGet("/items/{id}", (HttpContext http, IDomainDataCache cache) =>
                cache.GetOrSetAsync(http, _ => Task.FromResult("value-" + Interlocked.Increment(ref runs)), http.RequestAborted))
            .CacheOutputWithDomain("catalog");
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static async Task<(string Body, string Diagnostics)> ReadAsync(HttpClient client, int id = 0)
    {
        using HttpResponseMessage response =
            await client.GetAsync("/items/" + id, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken),
            response.Headers.GetValues("X-CacheOrchestrator").Single());
    }
}
