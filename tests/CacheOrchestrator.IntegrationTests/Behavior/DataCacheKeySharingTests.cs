using CacheOrchestrator.DataCache;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.OutputCache;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace CacheOrchestrator.IntegrationTests.Behavior;

/// <summary>Data Cache stores application values, so request representation and host do not split entries by default.</summary>
public sealed class DataCacheKeySharingTests
{
    private static readonly (string Accept, string? Encoding, string Host)[] Requests =
    [
        ("application/json", "gzip, br", "shop.example.com"),
        ("*/*", null, "shop.example.com"),
        ("text/html,application/xhtml+xml", "br", "shop.example.com"),
        ("application/json", "gzip", "localhost"),
        ("application/xml", "zstd", "localhost"),
        ("*/*", "identity", "SHOP.example.com"),
    ];

    [Fact]
    public async Task Defaults_ShareEntityAndUrlEntries_AndWarnOncePerDomain()
    {
        (int factories, string[] warnings) = await RunAsync([]);

        factories.Should().Be(2, "one entity entry and one URL entry serve every client");
        warnings.Should().ContainSingle().Which.Should().Contain("shop.example.com").And.Contain("VaryOnPublicAddress");
    }

    [Fact]
    public async Task ExplicitVaryOnPublicAddress_SeparatesHostsWithoutWarning()
    {
        (int factories, string[] warnings) = await RunAsync(new() { ["DataCache:VaryOnPublicAddress"] = "true" });

        factories.Should().Be(4, "two hosts each fill an entity entry and a URL entry");
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task ExplicitSharedVaryByAccept_StillSeparatesDataCache()
    {
        (int factories, _) = await RunAsync(new() { ["VaryByAccept"] = "true" });

        factories.Should().Be(8, "four distinct Accept values each fill two entries");
    }

    [Fact]
    public async Task ExplicitFalse_ConfirmsSharingWithoutWarning()
    {
        (int factories, string[] warnings) = await RunAsync(new() { ["DataCache:VaryOnPublicAddress"] = "false" });

        factories.Should().Be(2);
        warnings.Should().BeEmpty();
    }

    private static async Task<(int Factories, string[] Warnings)> RunAsync(Dictionary<string, string?> settings)
    {
        var log = new CollectingLoggerProvider();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(log);
        builder.Configuration.AddInMemoryCollection(settings.Select(pair =>
            KeyValuePair.Create("Cache:Domains:catalog:" + pair.Key, pair.Value)));
        builder.Configuration["Cache:Domains:catalog:OutputCache:Enabled"] = "false";
        builder.Services.AddCacheOrchestrator(builder.Configuration);
        await using WebApplication app = builder.Build();
        app.UseCacheOrchestrator();
        int factories = 0;
        app.MapGet("/items/{id}", (HttpContext http, string id, IDomainDataCache cache) =>
                cache.GetOrSetEntityAsync(http, _ => Task.FromResult<string?>(id + Interlocked.Increment(ref factories))))
            .CacheOutputWithDomain("catalog", resourceRouteKey: "id", entityKind: "items");
        app.MapGet("/summary", (HttpContext http, IDomainDataCache cache) =>
                cache.GetOrSetAsync(http, _ => Task.FromResult("s" + Interlocked.Increment(ref factories))))
            .CacheOutputWithDomain("catalog");
        await app.StartAsync(TestContext.Current.CancellationToken);
        using HttpClient client = app.GetTestClient();

        foreach ((string accept, string? encoding, string host) in Requests)
        {
            foreach (string path in new[] { "/items/42", "/summary" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Host = host;
                request.Headers.TryAddWithoutValidation("Accept", accept);
                if (encoding is not null)
                    request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
                using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
                response.EnsureSuccessStatusCode();
            }
        }

        return (factories, log.Warnings.Where(message => message.Contains("shares Data Cache entries")).ToArray());
    }

    private sealed class CollectingLoggerProvider : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Dispose() { }

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Warnings.Enqueue(formatter(state, exception));
        }
    }
}
