using CacheOrchestrator.Configuration;
using CacheOrchestrator.Entity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace CacheOrchestrator.OutputCache;

internal static class CacheResponseTagStaging
{
    private const string HeaderName = "X-CacheOrchestrator-Staged-Tags";
    private static readonly object DomainKey = new();

    public static void Initialize(HttpContext http, string domain)
    {
        http.Items[DomainKey] = domain;
        Update(http);
    }

    public static void Update(HttpContext http)
    {
        if (!http.Items.TryGetValue(DomainKey, out object? value) || value is not string domain)
            return;

        ICacheOrchestratorFeature feature = CacheOrchestratorFeatureAccessor.GetOrCreate(http);
        http.Response.Headers[HeaderName] = new StringValues([.. Collect(feature, domain)]);
    }

    public static IReadOnlyList<string>? Take(HttpContext http)
    {
        if (!http.Response.Headers.TryGetValue(HeaderName, out StringValues values))
            return null;

        http.Response.Headers.Remove(HeaderName);
        return values.Where(static value => !string.IsNullOrEmpty(value)).Select(static value => value!).ToArray();
    }

    public static IReadOnlyList<string> Collect(ICacheOrchestratorFeature feature, string domain)
    {
        List<string> tags = [CacheTags.Domain(domain)];
        HashSet<string> seen = new(tags, StringComparer.Ordinal);

        void Add(string tag)
        {
            if (seen.Add(tag))
                tags.Add(tag);
        }

        if (feature.EntityKind is { Length: > 0 } entityKind)
        {
            Add(CacheTags.EntityKind(domain, entityKind));
            if (feature.ResourceId is { Length: > 0 } resourceId)
                Add(CacheTags.Entity(domain, entityKind, resourceId));
        }

        if (feature.PendingEntityFootprint is { } footprint
            && !ReferenceEquals(footprint, EntityFootprint.Empty))
        {
            foreach (string tag in footprint.ToTags(domain))
                Add(tag);
        }

        return tags;
    }
}
