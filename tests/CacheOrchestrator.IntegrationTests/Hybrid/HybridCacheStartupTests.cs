using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.HttpBus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CacheOrchestrator.IntegrationTests.Hybrid;

public class HybridCacheStartupTests
{
    [Theory]
    [InlineData(null, false, "no enabled cluster bus")]
    [InlineData("Static", false, "no enabled cluster bus")]
    [InlineData("Null", true, "local-only membership")]
    [InlineData("Static", true, null)]
    public async Task Distributed_cache_warning_reflects_registered_transport_and_membership(
        string? membership, bool enabled, string? reason)
    {
        var warnings = await StartAsync(services => services.AddSingleton(Substitute.For<IDistributedCache>()),
            membership, enabled);

        if (reason is null)
            warnings.Should().BeEmpty();
        else
            warnings.Should().ContainSingle().Which.Should().Contain(reason).And.Contain("footprint markers")
                .And.Contain("HttpBus").And.NotContain("test-only-key");
    }

    [Fact]
    public async Task Local_only_and_disabled_cache_layers_do_not_warn()
    {
        (await StartAsync(_ => { })).Should().BeEmpty();
        (await StartAsync(services => services.AddDistributedMemoryCache())).Should().BeEmpty();
        foreach (HybridCacheEntryFlags flags in new[] { HybridCacheEntryFlags.DisableLocalCache, HybridCacheEntryFlags.DisableDistributedCache })
        {
            var warnings = await StartAsync(services =>
            {
                services.AddSingleton(Substitute.For<IDistributedCache>());
                services.Configure<HybridCacheOptions>(options =>
                    options.DefaultEntryOptions = new HybridCacheEntryOptions { Flags = flags });
            });
            warnings.Should().BeEmpty();
        }
    }

    private static async Task<List<string>> StartAsync(Action<IServiceCollection> configure,
        string? membership = null, bool enabled = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var log = new WarningLog();
        builder.Logging.ClearProviders().AddProvider(log);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cache:Cluster:Bus:Enabled"] = enabled.ToString(),
            ["Cache:Cluster:Bus:Membership"] = membership ?? "Null",
            ["Cache:Cluster:Bus:ApiKey"] = "test-only-key",
            ["Cache:Cluster:Bus:Static:Instances:0:Id"] = "peer",
            ["Cache:Cluster:Bus:Static:Instances:0:Url"] = "http://peer.invalid"
        });
        builder.Services.AddHybridCache();
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration, cache =>
        {
            if (membership is not null)
                cache.AddHttpClusterBus();
        });
        builder.Services.AddCacheOrchestratorHybridCache();
        configure(builder.Services);
        await using WebApplication app = builder.Build();
        if (enabled)
            app.MapCacheOrchestratorHttpBus();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return log.Messages;
    }

    private sealed class WarningLog : ILoggerProvider, ILogger
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) =>
            categoryName == "CacheOrchestrator.HybridCache.HybridCacheStartupDiagnostics" ? this : NullLogger.Instance;
        public void Dispose() { }
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Messages.Add(formatter(state, exception));
        }
    }
}
