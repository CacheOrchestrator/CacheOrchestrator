using Microsoft.AspNetCore.Http;
using CacheOrchestrator.Entity;

namespace CacheOrchestrator.DataCache;

/// <summary>
/// Generic extensions for <see cref="IDomainDataCache"/> to avoid manual <c>.ToString()</c> calls.
/// </summary>
public static class IDomainDataCacheExtensions
{
    /// <summary>
    /// Sets entity identity on the request for data-cache-only endpoints using a generic resource id.
    /// </summary>
    public static void SetEntityIdentity<TId>(
        this IDomainDataCache cache,
        HttpContext http,
        string entityKind,
        TId resourceId) where TId : notnull
    {
        ArgumentNullException.ThrowIfNull(cache);
        cache.SetEntityIdentity(http, entityKind, ResourceId.Format(resourceId));
    }
}
