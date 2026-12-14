using CacheOrchestrator.Configuration;
using CacheOrchestrator.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CacheOrchestrator.AspNetCore.UnitTests.Configuration;

public class DomainAuthStartupDiagnosticsTests
{
    [Fact]
    public async Task Startup_combines_inherited_risks_once_and_respects_domain_overrides()
    {
        List<string> messages = await StartAsync(new()
        {
            ["DomainDefaults:AuthBypassMode"] = "AuthorizationHeaderOnly",
            ["DomainDefaults:VaryByAuthClaims:0"] = "tenant_id",
            ["DomainDefaults:VaryByAuthClaims:1"] = "sub",
            ["DomainDefaults:RequireAllAuthClaims"] = "true",
            ["Domains:strict:Version"] = "1",
            ["Domains:profile:RequireAllAuthClaims"] = "false",
            ["Domains:public:AuthBypassMode"] = "AuthenticatedOrAuthorization",
            ["Domains:public:RequireAllAuthClaims"] = "false",
            ["Domains:disabled:RequireAllAuthClaims"] = "false",
            ["Domains:disabled:OutputCache:Enabled"] = "false",
            ["Domains:disabled:DataCache:Enabled"] = "false"
        });

        string warning = messages.Should().ContainSingle().Which;
        warning.Should().Contain("'profile'").And.Contain("AuthorizationHeaderOnly")
            .And.Contain("Cookie authentication").And.Contain("RequireAllAuthClaims=false")
            .And.Contain("Missing VaryByAuthClaims").And.NotContain("tenant_id");
    }

    [Fact]
    public async Task Startup_reports_sharing_and_incomplete_strict_configuration_without_rejecting_them()
    {
        List<string> messages = await StartAsync(new()
        {
            ["DomainDefaults:DataCache:Enabled"] = "false",
            ["Domains:tiles:AuthBypassMode"] = "Never",
            ["Domains:tiles:VaryOutputCacheByUser"] = "false",
            ["Domains:names:AuthBypassMode"] = "Never",
            ["Domains:products:DataCacheRespectAuthBypass"] = "false",
            ["Domains:products:DataCache:Enabled"] = "true",
            ["Domains:products:OutputCache:Enabled"] = "false",
            ["Domains:ignored:DataCacheRespectAuthBypass"] = "false",
            ["Domains:incomplete:RequireAllAuthClaims"] = "true",
            ["Domains:partial:AuthBypassMode"] = "Never",
            ["Domains:partial:VaryByAuthClaims:0"] = "sub",
            ["Domains:partial:VaryByAuthClaims:1"] = "tenant_id"
        });

        messages.Should().HaveCount(5);
        messages.Single(m => m.Contains("'tiles'")).Should().Contain("VaryOutputCacheByUser=false");
        messages.Single(m => m.Contains("'names'")).Should().Contain("display name");
        messages.Single(m => m.Contains("'products'")).Should().Contain("DataCacheRespectAuthBypass=false");
        messages.Single(m => m.Contains("'incomplete'")).Should().Contain("bypasses both server caches");
        messages.Single(m => m.Contains("'partial'")).Should().Contain("Missing VaryByAuthClaims");
    }

    [Fact]
    public async Task Startup_checks_defaults_without_named_domains_and_keeps_safe_defaults_quiet()
    {
        (await StartAsync(new())).Should().BeEmpty();
        List<string> messages = await StartAsync(new()
        {
            ["DomainDefaults:AuthBypassMode"] = "AuthorizationHeaderOnly"
        });
        messages.Should().ContainSingle().Which.Should().Contain("DomainDefaults").And.Contain("Cookie authentication");
    }

    private static async Task<List<string>> StartAsync(Dictionary<string, string?> settings)
    {
        var logger = new WarningLog();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings.Select(kv =>
            KeyValuePair.Create("Shop:" + kv.Key, kv.Value)));
        builder.Services.AddSingleton<ILogger<DomainAuthStartupDiagnostics>>(logger);
        builder.Services.AddCacheOrchestratorAspNetCore(builder.Configuration, configSection: "Shop");
        await using WebApplication app = builder.Build();
        await app.StartAsync(TestContext.Current.CancellationToken);
        return logger.Messages;
    }

    private sealed class WarningLog : ILogger<DomainAuthStartupDiagnostics>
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
