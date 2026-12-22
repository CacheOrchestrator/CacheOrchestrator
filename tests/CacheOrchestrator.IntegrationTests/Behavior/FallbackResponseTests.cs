using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Entity;
using CacheOrchestrator.Invalidation;
using CacheOrchestrator.OutputCache;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CacheOrchestrator.IntegrationTests.Behavior;

/// <summary>A fail-safe value protects the caller, but Output Cache must not keep it for its own TTL.</summary>
public sealed class FallbackResponseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowSourceAfterAnInvalidation_ServesTheOldValueOnlyUntilTheRefreshEnds(bool entity)
    {
        var source = new Source();
        await using WebApplication app = await StartAsync(source, dataTtl: 60);
        using HttpClient client = app.GetTestClient();
        string path = entity ? "/entities/1" : "/items/1";
        (await ReadAsync(client, path)).Value.Should().Be("1");

        source.Current = 2;
        source.Hold();
        await app.Services.GetRequiredService<ICacheOrchestratorInvalidator>().InvalidateDomainAsync("catalog", Token);
        // One request runs the source and the others wait for it. All of them receive the previous value.
        Response[] during = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ReadAsync(client, path)));
        during.Should().OnlyContain(r => r.Value == "1" && r.Header.Contains("oc=miss"));
        source.Release.SetResult();
        await Task.Delay(300, Token);

        (await ReadAsync(client, path)).Value.Should().Be("2");
        Response stored = await ReadAsync(client, path);
        stored.Value.Should().Be("2");
        stored.Header.Should().Contain("oc=hit", "a fresh value is stored again");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailingSource_DoesNotStoreTheFallbackOrItsLaterHits(bool entity)
    {
        var source = new Source();
        await using WebApplication app = await StartAsync(source, dataTtl: 1);
        using HttpClient client = app.GetTestClient();
        string path = entity ? "/entities/1" : "/items/1";
        await ReadAsync(client, path);
        await Task.Delay(1300, Token);
        source.Fail = true;

        Response first = await ReadAsync(client, path);
        first.Value.Should().Be("1");
        first.Header.Should().Contain("dc=stale");
        // FusionCache now reports the fallback as an ordinary hit until its throttle period ends.
        for (int i = 0; i < 3; i++)
        {
            Response next = await ReadAsync(client, path);
            next.Value.Should().Be("1");
            next.Header.Should().Contain("oc=miss").And.Contain("dc=hit");
        }
    }

    [Fact]
    public async Task EagerRefresh_StillStoresTheValidValue()
    {
        var source = new Source();
        await using WebApplication app = await StartAsync(source, dataTtl: 10, eager: true);
        using HttpClient client = app.GetTestClient();
        await ReadAsync(client, "/items/1");
        await Task.Delay(1500, Token);
        source.Hold();

        Response current = await ReadAsync(client, "/items/1");
        current.Header.Should().Contain("oc=miss").And.Contain("dc=hit");
        await source.Started.WaitAsync(Token);
        (await ReadAsync(client, "/items/1")).Header.Should().Contain("oc=hit");
        source.Release.SetResult();
    }

    private static async Task<Response> ReadAsync(HttpClient client, string path)
    {
        using HttpResponseMessage response = await client.GetAsync(path, Token);
        response.EnsureSuccessStatusCode();
        return new Response(
            await response.Content.ReadAsStringAsync(Token),
            response.Headers.GetValues("X-CacheOrchestrator").Single());
    }

    private static async Task<WebApplication> StartAsync(Source source, int dataTtl, bool eager = false)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:EmitDiagnosticsHeaders"] = "true",
            ["Cache:Domains:catalog:Version"] = "1",
            ["Cache:Domains:catalog:OutputCache:TtlSeconds"] = dataTtl >= 60 ? "300" : "1",
            ["Cache:Domains:catalog:DataCache:TtlSeconds"] = dataTtl.ToString(),
            ["Cache:Domains:catalog:FusionCache:JitterSeconds"] = "0",
            ["Cache:Domains:catalog:FusionCache:EagerRefreshRatio"] = eager ? "0.1" : "0",
        });
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration);
        builder.Services.AddCacheOrchestratorFusionCache(builder.Configuration);
        WebApplication app = builder.Build();
        app.UseCacheOrchestrator();
        app.MapGet("/items/{id}", (int id, HttpContext http, IDomainDataCache cache) =>
                cache.GetOrSetAsync(http, source.ReadAsync, http.RequestAborted))
            .CacheOutputWithDomain("catalog");
        app.MapGet("/entities/{id}", (int id, HttpContext http, IDomainDataCache cache) =>
                cache.GetOrSetEntityAsync<string>(
                    http,
                    async token => EntityCache.Create(await source.ReadAsync(token)),
                    http.RequestAborted))
            .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "items");
        await app.StartAsync(Token);
        return app;
    }

    private sealed record Response(string Value, string Header);

    private sealed class Source
    {
        private int _current = 1;
        private volatile TaskCompletionSource? _started;

        public int Current { get => Volatile.Read(ref _current); set => Volatile.Write(ref _current, value); }
        public bool Fail { get; set; }
        public Task Started => _started!.Task;
        public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Hold()
        {
            Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public async Task<string> ReadAsync(CancellationToken cancellationToken)
        {
            string value = Current.ToString();
            if (_started is { } started)
            {
                started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return Fail ? throw new InvalidOperationException("source down") : value;
        }
    }
}
