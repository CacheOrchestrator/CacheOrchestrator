using CacheOrchestrator.Configuration;
using CacheOrchestrator.Entity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace CacheOrchestrator.OutputCache;

internal static class CacheResponseTagStaging
{
    private const string HeaderName = "X-CacheOrchestrator-Staged-Tags";
    private static readonly object OriginKey = new();
    private sealed record Origin(string Domain, string? Kind, string? Id);

    public static void Initialize(HttpContext http, string domain)
    {
        ICacheOrchestratorFeature feature = CacheOrchestratorFeatureAccessor.GetOrCreate(http);
        http.Items[OriginKey] = new Origin(domain, feature.EntityKind, feature.ResourceId);
        Update(http);
    }

    public static void Update(HttpContext http)
    {
        if (!http.Items.TryGetValue(OriginKey, out object? value) || value is not Origin origin)
            return;

        ICacheOrchestratorFeature feature = CacheOrchestratorFeatureAccessor.GetOrCreate(http);
        http.Response.Headers[HeaderName] = new StringValues([.. Collect(feature, origin.Domain, origin.Kind, origin.Id)]);
    }

    public static IReadOnlyList<string>? Take(HttpContext http)
    {
        if (!http.Response.Headers.TryGetValue(HeaderName, out StringValues values))
            return null;

        http.Response.Headers.Remove(HeaderName);
        return values.Where(static value => !string.IsNullOrEmpty(value)).Select(static value => value!).ToArray();
    }

    public static IReadOnlyList<string> Collect(ICacheOrchestratorFeature feature, string domain,
        string? routeKind = null, string? routeId = null)
    {
        List<string> tags = [CacheTags.Domain(domain)];
        HashSet<string> seen = new(tags, StringComparer.Ordinal);

        void Add(string tag)
        {
            if (seen.Add(tag))
                tags.Add(tag);
        }

        void AddEntity(string? kind, string? id)
        {
            if (string.IsNullOrEmpty(kind))
                return;
            Add(CacheTags.EntityKind(domain, kind));
            if (!string.IsNullOrEmpty(id))
                Add(CacheTags.Entity(domain, kind, id));
        }

        // The data helper may already point at a related entity on its first call.
        if (routeKind != feature.EntityKind || routeId != feature.ResourceId)
            AddEntity(routeKind, routeId);
        AddEntity(feature.EntityKind, feature.ResourceId);

        if (feature.PendingEntityFootprint is { } footprint
            && !ReferenceEquals(footprint, EntityFootprint.Empty))
        {
            foreach (string tag in footprint.ToTags(domain))
                Add(tag);
        }

        return tags;
    }
}
