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
        if (!http.Items.TryGetValue(OriginKey, out object? value) || value is not Origin origin
            || http.Response.HasStarted)
        {
            return;
        }

        ICacheOrchestratorFeature feature = CacheOrchestratorFeatureAccessor.GetOrCreate(http);
        http.Response.Headers[HeaderName] = new StringValues([.. Collect(feature, origin.Domain, origin.Kind, origin.Id)]);
    }

    public static void BeginReplay(HttpContext http)
    {
        // OC copies stored headers after ServeFromCacheAsync. A 304 may omit the tag snapshot.
        // Never mistake the initial route tags for the stored response's dependencies.
        if (http.Items.ContainsKey(OriginKey))
            http.Response.Headers.Remove(HeaderName);
    }

    public static IReadOnlyList<string>? Take(HttpContext http, bool hit, out bool missingSnapshot)
    {
        // End staging even if the endpoint cleared the headers. Late reads still update the
        // server footprint, but must not reopen response headers during or after OnStarting.
        http.Items.Remove(OriginKey, out object? value);
        missingSnapshot = false;
        if (http.Response.Headers.TryGetValue(HeaderName, out StringValues values))
        {
            http.Response.Headers.Remove(HeaderName);
            // The header is gone, so the array is not shared. An endpoint can still have put blanks into it.
            string[] stored = values.ToArray()!;
            return Array.TrueForAll(stored, static tag => !string.IsNullOrEmpty(tag))
                ? stored
                : [.. stored.Where(static tag => !string.IsNullOrEmpty(tag))];
        }

        if (value is not Origin origin)
            return null;

        missingSnapshot = true;
        if (hit)
            return [];

        // Response.Clear() removed the header. Only the live request knows the full footprint.
        return Collect(CacheOrchestratorFeatureAccessor.GetOrCreate(http), origin.Domain, origin.Kind, origin.Id);
    }

    public static IReadOnlyList<string> Collect(ICacheOrchestratorFeature feature, string domain,
        string? routeKind = null, string? routeId = null)
    {
        List<string> tags = [CacheTags.Domain(domain)];
        // Most responses have a few tags. A set pays off only for long footprints.
        HashSet<string>? seen = null;

        void Add(string tag)
        {
            if (seen is null && tags.Count == 16)
                seen = new(tags, StringComparer.Ordinal);
            if (seen?.Add(tag) ?? !tags.Contains(tag))
                tags.Add(tag);
        }

        void AddEntity(string? kind, string? id)
        {
            if (string.IsNullOrEmpty(kind))
                return;
            Add(CacheTags.EntityKind(domain, kind));
            Add(string.IsNullOrEmpty(id)
                ? CacheTags.EntitySet(domain, kind)
                : CacheTags.Entity(domain, kind, id));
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
