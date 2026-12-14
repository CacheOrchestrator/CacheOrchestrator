namespace CacheOrchestrator.Configuration;

// Keep startup diagnostics and request snapshots on the same precedence rules.
internal readonly record struct DomainAuthSettings(
    AuthBypassMode Mode,
    bool VaryByUser,
    bool RequireAllClaims,
    string[]? ClaimTypes,
    bool DataCacheRespectAuthBypass)
{
    public static DomainAuthSettings Resolve(
        DomainHttpCacheSettings domain,
        DomainHttpCacheSettings defaults,
        HttpDomainRuntimeOverride? overlay = null) =>
        new(
            overlay?.AuthBypassMode ?? domain.AuthBypassMode ?? defaults.AuthBypassMode ?? AuthBypassMode.AuthenticatedOrAuthorization,
            overlay?.VaryOutputCacheByUser ?? domain.VaryOutputCacheByUser ?? defaults.VaryOutputCacheByUser ?? true,
            domain.RequireAllAuthClaims ?? defaults.RequireAllAuthClaims ?? false,
            overlay?.VaryByAuthClaims ?? domain.VaryByAuthClaims ?? defaults.VaryByAuthClaims,
            overlay?.DataCacheRespectAuthBypass ?? domain.DataCacheRespectAuthBypass ?? defaults.DataCacheRespectAuthBypass ?? true);
}
