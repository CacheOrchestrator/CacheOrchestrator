using CacheOrchestrator.Configuration;

namespace CacheOrchestrator.Invalidation;

/// <summary>
/// Provides programmatic cache invalidation for CacheOrchestrator domains and tags.
/// </summary>
/// <remarks>
/// All methods are <strong>best-effort</strong>: they do not throw when the data cache or Output Cache
/// fails; inspect <see cref="CacheInvalidationResult"/> instead. Register
/// <see cref="ICacheInvalidationObserver"/> for audit/webhook hooks.
/// <para>Eviction does not cancel reads in progress. An earlier read can cache an older value
/// after successful eviction. To isolate new reads, change the domain <c>Version</c> across
/// hosts or bind an authoritative entity revision to the HTTP endpoint.</para>
/// </remarks>
public interface ICacheOrchestratorInvalidator
{
    /// <summary>
    /// Invalidates all cache entries (Output Cache and data cache) tagged for the domain
    /// (<c>domain:{name}</c>).
    /// Reads in progress can repopulate the same domain version after eviction.
    /// </summary>
    /// <param name="domain">The domain name (will be normalized).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured outcome (data-cache/Output success flags and errors).</returns>
    ValueTask<CacheInvalidationResult> InvalidateDomainAsync(
        string domain,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates multiple domains sequentially (each domain on its owning data-cache instance).
    /// Reads in progress can repopulate the same domain versions after eviction.
    /// Observers receive one <see cref="CacheInvalidationKind.Domains"/> before/after pair for the
    /// public batch operation. Individual domain outcomes are available in
    /// <see cref="CacheInvalidationResult.Parts"/>.
    /// </summary>
    /// <param name="domains">Domain names (null/whitespace entries ignored).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Aggregated outcome across all domains.</returns>
    ValueTask<CacheInvalidationResult> InvalidateDomainsAsync(
        IEnumerable<string> domains,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates a single entity (tag <c>entity:{domain}:{entityKind}:{resourceId}</c>)
    /// on the data-cache instance that owns the domain and on Output Cache.
    /// A read in progress can cache an older value after eviction.
    /// </summary>
    /// <remarks>
    /// Entries must have been stored with that entity tag (via <c>GetOrSetEntityAsync</c>
    /// and/or Output Cache <c>resourceRouteKey</c> + <c>entityKind</c>). Does not bump <c>Version</c>.
    /// A domain is a policy group; <paramref name="entityKind"/> is required because ids are not unique in a domain.
    /// </remarks>
    /// <param name="domain">Cache domain name.</param>
    /// <param name="entityKind">Resource type within the domain (e.g. <c>products</c>).</param>
    /// <param name="resourceId">Stable business id (e.g. product id).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured outcome.</returns>
    ValueTask<CacheInvalidationResult> InvalidateEntityAsync(
        string domain,
        string entityKind,
        string resourceId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates many entities of the same kind in one call (one Bus publish).
    /// Reads in progress can cache older values after eviction.
    /// </summary>
    /// <param name="domain">Cache domain name.</param>
    /// <param name="entityKind">Resource type within the domain.</param>
    /// <param name="resourceIds">Resource ids (null/whitespace entries ignored; duplicates removed).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured outcome.</returns>
    ValueTask<CacheInvalidationResult> InvalidateEntitiesAsync(
        string domain,
        string entityKind,
        IEnumerable<string> resourceIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates every entry tagged for an entity kind (<c>entitykind:{domain}:{entityKind}</c>).
    /// Reads in progress can cache older values after eviction.
    /// </summary>
    /// <remarks>
    /// Does not purge other kinds in the same domain. List/index entries are evicted only if they
    /// were written with the kind tag.
    /// </remarks>
    /// <param name="domain">Cache domain name.</param>
    /// <param name="entityKind">Resource type within the domain.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured outcome.</returns>
    ValueTask<CacheInvalidationResult> InvalidateEntityKindAsync(
        string domain,
        string entityKind,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates lists of an entity kind (<c>entityset:{domain}:{entityKind}</c>) and keeps single-entity entries.
    /// Use it after a write that can change which rows a list contains or how they are ordered.
    /// Reads in progress can cache older values after eviction.
    /// </summary>
    /// <remarks>
    /// Covers endpoints bound with an entity kind and no resource id, and entries written by the entity-set helpers.
    /// <see cref="InvalidateEntityKindAsync"/> already includes them.
    /// </remarks>
    /// <param name="domain">Cache domain name.</param>
    /// <param name="entityKind">Resource type within the domain.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured outcome.</returns>
    ValueTask<CacheInvalidationResult> InvalidateEntitySetsAsync(
        string domain,
        string entityKind,
        CancellationToken cancellationToken = default)
    {
        string normalizedKind = DomainName.NormalizeEntityKind(entityKind);
        return string.IsNullOrWhiteSpace(domain) || string.IsNullOrEmpty(normalizedKind)
            ? ValueTask.FromResult(CacheInvalidationResult.Skipped("Domain or entityKind was null or whitespace."))
            : InvalidateTagsAsync([CacheTags.EntitySet(DomainName.Normalize(domain), normalizedKind)], cancellationToken);
    }

    /// <summary>
    /// Evicts the given tags from every registered data-cache instance and from Output Cache.
    /// Reads in progress can cache older values after eviction.
    /// </summary>
    /// <remarks>
    /// Prefer <see cref="InvalidateDomainAsync"/> / <see cref="InvalidateEntityAsync"/> when possible.
    /// Use this for custom tags you attached yourself.
    /// </remarks>
    /// <param name="tags">Tag strings (e.g. <c>domain:store</c>, <c>entity:store:products:42</c>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Structured outcome.</returns>
    ValueTask<CacheInvalidationResult> InvalidateTagsAsync(
        IEnumerable<string> tags,
        CancellationToken cancellationToken = default);
}
