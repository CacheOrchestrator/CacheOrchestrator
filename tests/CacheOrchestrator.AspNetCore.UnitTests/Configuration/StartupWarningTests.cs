using CacheOrchestrator.Cluster;
using CacheOrchestrator.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.AspNetCore.UnitTests.Configuration;

public class StartupWarningTests
{
    [Theory]
    [InlineData("Redis", false, "app-cache", "cluster bus is off", "default Namespace")]
    [InlineData("Redis", true, "shop", null, null)]
    [InlineData("InMemory", false, "app-cache", null, null)]
    public async Task SharedOutputCache_WarnsWithoutBusAndWithDefaultNamespace(
        string provider, bool busEnabled, string ns, string? busWarning, string? namespaceWarning)
    {
        CacheOrchestratorHttpOptions http = new() { OutputCache = { Provider = provider } };
        CacheOrchestratorOptions core = new() { Namespace = ns };
        IClusterCommandBus bus = Substitute.For<IClusterCommandBus>();
        bus.IsEnabled.Returns(busEnabled);
        WarningLog<MultiInstanceStartupDiagnostics> log = new();

        await new MultiInstanceStartupDiagnostics(Options.Create(http), Options.Create(core), bus, log)
            .StartAsync(TestContext.Current.CancellationToken);

        string?[] expected = [namespaceWarning, busWarning];
        log.Messages.Should().HaveCount(expected.Count(static text => text is not null));
        foreach (string text in expected.OfType<string>())
            log.Messages.Should().Contain(message => message.Contains(text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ScheduledUpdateUtc_WithoutOffset_IsReported()
    {
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            // The binder reads the first value in the server's local time zone.
            ["Cache:Domains:local:ClientCache:ScheduledUpdateUtc"] = "2030-12-01T03:00:00",
            ["Cache:Domains:utc:ClientCache:ScheduledUpdateUtc"] = "2030-12-01T03:00:00Z",
            ["Cache:Domains:offset:ClientCache:ScheduledUpdateUtc"] = "2030-12-01T03:00:00+01:00",
            ["Cache:DomainDefaults:ClientCache:ScheduledUpdateUtc"] = "2030-12-01 03:00"
        }).Build();
        WarningLog<ScheduledUpdateStartupDiagnostics> log = new();

        await new ScheduledUpdateStartupDiagnostics(configuration.GetSection("Cache"), log)
            .StartAsync(TestContext.Current.CancellationToken);

        log.Messages.Should().HaveCount(2);
        log.Messages.Should().Contain(message => message.Contains("Domains:local", StringComparison.Ordinal));
        log.Messages.Should().Contain(message => message.Contains("DomainDefaults", StringComparison.Ordinal));
    }

    private sealed class WarningLog<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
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
