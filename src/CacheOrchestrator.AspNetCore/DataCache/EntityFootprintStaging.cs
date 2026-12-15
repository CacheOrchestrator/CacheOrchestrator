using CacheOrchestrator.Configuration;
using CacheOrchestrator.Entity;
using CacheOrchestrator.OutputCache;
using Microsoft.AspNetCore.Http;

namespace CacheOrchestrator.DataCache;

/// <summary>
/// Stages an <see cref="EntityFootprint"/> on the request for Output Cache late tagging.
/// </summary>
internal static class EntityFootprintStaging
{
    public static void Stage(HttpContext http, EntityFootprint footprint)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (footprint is null || ReferenceEquals(footprint, EntityFootprint.Empty))
            return;

        ICacheOrchestratorFeature feature = CacheOrchestratorFeatureAccessor.GetOrCreate(http);

        if (feature.PendingEntityFootprint is { } previous)
        {
            // Merge replaces the primary. The response still depends on the earlier read.
            if (previous.Primary is { } prior && footprint.Primary is { } next && prior != next)
                previous = previous.WithDependsOn([prior]);
            footprint = previous.Merge(footprint);
        }
        feature.PendingEntityFootprint = footprint;
        CacheResponseTagStaging.Update(http);
    }
}
