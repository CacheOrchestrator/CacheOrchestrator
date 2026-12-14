using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.Configuration;

/// <summary>Report potential sharing of personalized data once per configured domain at host startup.</summary>
internal sealed class DomainAuthStartupDiagnostics(
    IOptionsMonitor<CacheOrchestratorHttpOptions> httpOptions,
    IOptionsMonitor<CacheOrchestratorOptions> coreOptions,
    ILogger<DomainAuthStartupDiagnostics> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!logger.IsEnabled(LogLevel.Warning))
            return Task.CompletedTask;

        CacheOrchestratorHttpOptions http = httpOptions.CurrentValue;
        CacheOrchestratorOptions core = coreOptions.CurrentValue;
        bool defaultDataEnabled = core.DomainDefaults.DataCache?.Enabled ?? true;
        if (http.Domains.Count == 0)
            Check("DomainDefaults", http.DomainDefaults, http.DomainDefaults, defaultDataEnabled);

        foreach ((string domain, DomainHttpCacheSettings settings) in http.Domains)
        {
            core.Domains.TryGetValue(domain, out CacheOrchestratorOptions.DomainCacheSettings? data);
            Check(domain, settings, http.DomainDefaults, data?.DataCache?.Enabled ?? defaultDataEnabled);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void Check(string domain, DomainHttpCacheSettings settings, DomainHttpCacheSettings defaults, bool dataEnabled)
    {
        bool outputEnabled = settings.OutputCache?.Enabled ?? defaults.OutputCache?.Enabled ?? true;
        if (!outputEnabled && !dataEnabled)
            return;

        var auth = DomainAuthSettings.Resolve(settings, defaults);
        bool hasClaims = auth.ClaimTypes is { Length: > 0 };
        if (auth.RequireAllClaims)
        {
            if (!auth.VaryByUser || !hasClaims)
            {
                logger.LogWarning(
                    "Cache domain '{Domain}' bypasses both server caches. RequireAllAuthClaims=true needs " +
                    "VaryOutputCacheByUser=true and a nonempty VaryByAuthClaims list.", domain);
            }
            return;
        }

        List<string> warnings = [];
        if (auth.Mode == AuthBypassMode.AuthorizationHeaderOnly)
        {
            warnings.Add("Cookie authentication alone does not trigger bypass. Use AuthenticatedOrAuthorization to bypass signed-in requests.");
        }

        bool independentData = dataEnabled && !auth.DataCacheRespectAuthBypass;
        if (independentData)
        {
            warnings.Add("DataCacheRespectAuthBypass=false allows a factory result to be cached even when authentication would bypass Output Cache. Use only for shareable data.");
        }

        if (!auth.VaryByUser && (auth.Mode != AuthBypassMode.AuthenticatedOrAuthorization || independentData))
        {
            warnings.Add("VaryOutputCacheByUser=false allows callers to share entries. Enable user variation for personalized data.");
        }
        else if (auth.VaryByUser && (auth.Mode is AuthBypassMode.Never or AuthBypassMode.AuthorizationHeaderOnly || independentData))
        {
            if (hasClaims)
                warnings.Add("Missing VaryByAuthClaims values can leave different users with the same key. For personalized data enable RequireAllAuthClaims and include a unique user identifier.");
            else if (auth.Mode == AuthBypassMode.Never)
                warnings.Add("A display name can be shared by multiple users. For personalized data set VaryByAuthClaims to a unique user identifier and enable RequireAllAuthClaims.");
        }

        if (warnings.Count > 0)
        {
            logger.LogWarning(
                "Cache domain '{Domain}' uses AuthBypassMode={AuthBypassMode} and RequireAllAuthClaims=false. {Guidance}",
                domain, auth.Mode, string.Join(" ", warnings));
        }
    }
}
