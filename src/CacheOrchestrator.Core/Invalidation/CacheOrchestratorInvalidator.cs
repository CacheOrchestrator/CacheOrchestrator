using CacheOrchestrator.Admin;
using CacheOrchestrator.Cluster;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Diagnostics;
using CacheOrchestrator.Orchestration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Diagnostics;

namespace CacheOrchestrator.Invalidation;

/// <summary>
/// Default <see cref="ICacheOrchestratorInvalidator"/> that evicts by tag on the data-cache
/// provider (correct instance for domain/entity, all instances for arbitrary tags) and on the
/// optional HTTP Output Cache sink.
/// When a non-null cluster bus is enabled, publishes <see cref="InvalidateCommand"/> after local apply
/// (unless applying under <see cref="ClusterCommandScope"/> remote).
/// </summary>
internal sealed class CacheOrchestratorInvalidator : ICacheOrchestratorInvalidator
{
    private readonly IDataCacheProvider _dataCache;
    private readonly IDomainCacheOptionsProvider _domainOptionsProvider;
    private readonly IHttpCacheInvalidationSink _httpCache;
    private readonly IOptionsMonitor<CacheOrchestratorOptions> _options;
    private readonly IEnumerable<ICacheInvalidationObserver> _observers;
    private readonly ILogger<CacheOrchestratorInvalidator> _logger;
    private readonly IAdminStatsCollector _adminStats;
    private readonly IClusterCommandBus _clusterBus;
    private readonly ClusterCommandFactory? _clusterCommands;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheOrchestratorInvalidator"/> class.
    /// </summary>
    public CacheOrchestratorInvalidator(
        IDataCacheProvider dataCache,
        IDomainCacheOptionsProvider domainOptionsProvider,
        IHttpCacheInvalidationSink httpCache,
        IOptionsMonitor<CacheOrchestratorOptions> options,
        IEnumerable<ICacheInvalidationObserver> observers,
        ILogger<CacheOrchestratorInvalidator> logger,
        IAdminStatsCollector? adminStats = null,
        IClusterCommandBus? clusterBus = null,
        ClusterCommandFactory? clusterCommands = null)
    {
        ArgumentNullException.ThrowIfNull(dataCache);
        ArgumentNullException.ThrowIfNull(domainOptionsProvider);
        ArgumentNullException.ThrowIfNull(httpCache);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(observers);
        ArgumentNullException.ThrowIfNull(logger);

        _dataCache = dataCache;
        _domainOptionsProvider = domainOptionsProvider;
        _httpCache = httpCache;
        _options = options;
        _observers = observers;
        _logger = logger;
        _adminStats = adminStats ?? NoOpAdminStatsCollector.Instance;
        _clusterBus = clusterBus ?? NullClusterCommandBus.Instance;
        _clusterCommands = clusterCommands;
    }

    /// <inheritdoc />
    public ValueTask<CacheInvalidationResult> InvalidateDomainAsync(
        string domain,
        CancellationToken cancellationToken = default)
        => InvalidateDomainCoreAsync(domain, notifyObservers: true, cancellationToken);

    private ValueTask<CacheInvalidationResult> InvalidateDomainCoreAsync(
        string domain,
        bool notifyObservers,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(domain))
            return ValueTask.FromResult(CacheInvalidationResult.Skipped("Domain was null or whitespace."));

        string normalizedDomain = DomainName.Normalize(domain);
        return InvalidateScopedAsync(
            kind: CacheInvalidationKind.Domain,
            scopeLabel: normalizedDomain,
            tags: [CacheTags.Domain(normalizedDomain)],
            dataCacheInstanceName: ResolveDataCacheInstance(normalizedDomain),
            allDataCacheInstances: false,
            cancellationToken,
            notifyObservers: notifyObservers);
    }

    /// <inheritdoc />
    public async ValueTask<CacheInvalidationResult> InvalidateDomainsAsync(
        IEnumerable<string> domains,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(domains);

        List<string> requested = [];
        foreach (string? domain in domains)
        {
            if (!string.IsNullOrWhiteSpace(domain))
                requested.Add(domain);
        }

        if (requested.Count == 0)
            return CacheInvalidationResult.Skipped("No domains provided.");

        List<string> tags = new(requested.Count);
        List<string> scopes = new(requested.Count);
        for (int i = 0; i < requested.Count; i++)
        {
            string normalized = DomainName.Normalize(requested[i]);
            scopes.Add(normalized);
            tags.Add(CacheTags.Domain(normalized));
        }

        CacheInvalidationContext batch = new(
            CacheInvalidationKind.Domains,
            string.Join(',', scopes),
            tags,
            ResolveInvalidationOrigin());

        await NotifyBeforeAsync(batch, cancellationToken).ConfigureAwait(false);

        List<CacheInvalidationResult> parts = [];
        for (int i = 0; i < requested.Count; i++)
        {
            parts.Add(await InvalidateDomainCoreAsync(
                    requested[i],
                    notifyObservers: false,
                    cancellationToken)
                .ConfigureAwait(false));
        }

        var aggregate = CacheInvalidationResult.Aggregate(parts);
        return await NotifyAfterAsync(batch, aggregate, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<CacheInvalidationResult> InvalidateEntityAsync(
        string domain,
        string entityKind,
        string resourceId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(domain)
            || string.IsNullOrWhiteSpace(entityKind)
            || string.IsNullOrWhiteSpace(resourceId))
        {
            return ValueTask.FromResult(
                CacheInvalidationResult.Skipped("Domain, entityKind, or resourceId was null or whitespace."));
        }

        string normalizedDomain = DomainName.Normalize(domain);
        string normalizedKind = DomainName.NormalizeEntityKind(entityKind);
        if (string.IsNullOrEmpty(normalizedKind))
            return ValueTask.FromResult(CacheInvalidationResult.Skipped("EntityKind normalized to empty."));
        string normalizedResourceId = DomainName.NormalizeResourceId(resourceId);
        if (string.IsNullOrEmpty(normalizedResourceId))
            return ValueTask.FromResult(CacheInvalidationResult.Skipped("ResourceId normalized to empty."));

        string tag = CacheTags.Entity(normalizedDomain, normalizedKind, normalizedResourceId);
        return InvalidateScopedAsync(
            kind: CacheInvalidationKind.Entity,
            scopeLabel: $"{normalizedDomain}/{normalizedKind}/{normalizedResourceId}",
            tags: [tag],
            dataCacheInstanceName: ResolveDataCacheInstance(normalizedDomain),
            allDataCacheInstances: false,
            cancellationToken,
            domain: normalizedDomain,
            entityKind: normalizedKind,
            entityId: normalizedResourceId,
            resourceIds: [normalizedResourceId]);
    }

    /// <inheritdoc />
    public ValueTask<CacheInvalidationResult> InvalidateEntitiesAsync(
        string domain,
        string entityKind,
        IEnumerable<string> resourceIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resourceIds);

        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(entityKind))
        {
            return ValueTask.FromResult(
                CacheInvalidationResult.Skipped("Domain or entityKind was null or whitespace."));
        }

        string normalizedDomain = DomainName.Normalize(domain);
        string normalizedKind = DomainName.NormalizeEntityKind(entityKind);
        if (string.IsNullOrEmpty(normalizedKind))
            return ValueTask.FromResult(CacheInvalidationResult.Skipped("EntityKind normalized to empty."));

        List<string> ids = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string? raw in resourceIds)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string id = DomainName.NormalizeResourceId(raw);
            if (id.Length == 0 || !seen.Add(id))
                continue;

            ids.Add(id);
        }

        if (ids.Count == 0)
            return ValueTask.FromResult(CacheInvalidationResult.Skipped("No resourceIds provided."));

        string[] tags = new string[ids.Count];
        for (int i = 0; i < ids.Count; i++)
            tags[i] = CacheTags.Entity(normalizedDomain, normalizedKind, ids[i]);

        return InvalidateScopedAsync(
            kind: CacheInvalidationKind.Entity,
            scopeLabel: $"{normalizedDomain}/{normalizedKind}",
            tags: tags,
            dataCacheInstanceName: ResolveDataCacheInstance(normalizedDomain),
            allDataCacheInstances: false,
            cancellationToken,
            domain: normalizedDomain,
            entityKind: normalizedKind,
            entityId: ids.Count == 1 ? ids[0] : null,
            resourceIds: ids);
    }

    /// <inheritdoc />
    public ValueTask<CacheInvalidationResult> InvalidateEntityKindAsync(
        string domain,
        string entityKind,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(entityKind))
        {
            return ValueTask.FromResult(
                CacheInvalidationResult.Skipped("Domain or entityKind was null or whitespace."));
        }

        string normalizedDomain = DomainName.Normalize(domain);
        string normalizedKind = DomainName.NormalizeEntityKind(entityKind);
        if (string.IsNullOrEmpty(normalizedKind))
            return ValueTask.FromResult(CacheInvalidationResult.Skipped("EntityKind normalized to empty."));
        string tag = CacheTags.EntityKind(normalizedDomain, normalizedKind);
        return InvalidateScopedAsync(
            kind: CacheInvalidationKind.EntityKind,
            scopeLabel: $"{normalizedDomain}/{normalizedKind}",
            tags: [tag],
            dataCacheInstanceName: ResolveDataCacheInstance(normalizedDomain),
            allDataCacheInstances: false,
            cancellationToken,
            domain: normalizedDomain,
            entityKind: normalizedKind);
    }

    /// <inheritdoc />
    public ValueTask<CacheInvalidationResult> InvalidateEntitySetsAsync(
        string domain,
        string entityKind,
        CancellationToken cancellationToken = default)
    {
        string normalizedKind = DomainName.NormalizeEntityKind(entityKind);
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrEmpty(normalizedKind))
        {
            return ValueTask.FromResult(
                CacheInvalidationResult.Skipped("Domain or entityKind was null or whitespace."));
        }

        string normalizedDomain = DomainName.Normalize(domain);
        string tag = CacheTags.EntitySet(normalizedDomain, normalizedKind);
        // A tag command keeps the wire format that 3.1 peers understand, so its scope is the tag.
        return InvalidateScopedAsync(
            kind: CacheInvalidationKind.Tags,
            scopeLabel: tag,
            tags: [tag],
            dataCacheInstanceName: ResolveDataCacheInstance(normalizedDomain),
            allDataCacheInstances: false,
            cancellationToken,
            domain: normalizedDomain,
            entityKind: normalizedKind);
    }

    /// <inheritdoc />
    public ValueTask<CacheInvalidationResult> InvalidateTagsAsync(
        IEnumerable<string> tags,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tags);

        List<string> list = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string? tag in tags)
        {
            string? normalized = tag?.Trim();
            if (!string.IsNullOrEmpty(normalized) && seen.Add(normalized))
                list.Add(normalized);
        }

        if (list.Count == 0)
            return ValueTask.FromResult(CacheInvalidationResult.Skipped("No tags provided."));

        return InvalidateScopedAsync(
            kind: CacheInvalidationKind.Tags,
            scopeLabel: string.Join(',', list),
            tags: list,
            dataCacheInstanceName: null,
            allDataCacheInstances: true,
            cancellationToken);
    }

    private string ResolveDataCacheInstance(string normalizedDomain)
    {
        DomainCacheOptions domainOpts = _domainOptionsProvider.GetOrCreateDomainOptions(normalizedDomain);
        return domainOpts.DataCacheInstanceName;
    }

    private async ValueTask<CacheInvalidationResult> InvalidateScopedAsync(
        CacheInvalidationKind kind,
        string scopeLabel,
        IReadOnlyList<string> tags,
        string? dataCacheInstanceName,
        bool allDataCacheInstances,
        CancellationToken cancellationToken,
        string? domain = null,
        string? entityKind = null,
        string? entityId = null,
        IReadOnlyList<string>? resourceIds = null,
        bool notifyObservers = true)
    {
        CacheInvalidationContext observerContext = new(kind, scopeLabel, tags, ResolveInvalidationOrigin());

        using Activity? activity = CacheOrchestratorActivitySource.Source.StartActivity("cache.invalidate");
        string? logDomain = kind == CacheInvalidationKind.Domain ? scopeLabel : domain;
        activity?.SetTag("domain", logDomain);
        activity?.SetTag("entity_kind", entityKind);
        activity?.SetTag("cache.kind", kind.ToString());
        activity?.SetTag("cache.tag_count", tags.Count);

        if (notifyObservers)
            await NotifyBeforeAsync(observerContext, cancellationToken).ConfigureAwait(false);

        bool dataOk = true;
        bool outputOk = true;
        List<string> errors = [];

        string[] instanceNames = allDataCacheInstances
            ? [.. _options.CurrentValue.DataCacheInstances.Keys]
            : [dataCacheInstanceName ?? "default"];
        var dataRequests = new DataCacheInvalidationRequest[instanceNames.Length];
        for (int i = 0; i < instanceNames.Length; i++)
        {
            dataRequests[i] = new DataCacheInvalidationRequest
            {
                InstanceName = instanceNames[i],
                Tags = tags
            };
        }

        if (_dataCache is IDataCacheBatchInvalidator batchInvalidator)
        {
            try
            {
                await batchInvalidator.InvalidateBatchAsync(dataRequests, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                dataOk = false;
                string msg = $"DataCache batch ({_dataCache.Name}): {ex.Message}";
                errors.Add(msg);
                activity?.AddEvent(new ActivityEvent("dc.invalidate.failed"));
                _logger.LogWarning(
                    "Failed to batch-invalidate data-cache tags on {InstanceCount} instance(s) ({Provider}, {ErrorType})",
                    instanceNames.Length,
                    _dataCache.Name,
                    ex.GetType().Name);
            }
        }
        else
        {
            for (int i = 0; i < dataRequests.Length; i++)
            {
                try
                {
                    await _dataCache.InvalidateAsync(dataRequests[i], cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    dataOk = false;
                    string instanceName = instanceNames[i];
                    string msg = $"DataCache tags on '{instanceName}' ({_dataCache.Name}): {ex.Message}";
                    errors.Add(msg);
                    activity?.AddEvent(new ActivityEvent("dc.invalidate.failed"));
                    _logger.LogWarning(
                        "Failed to invalidate data-cache tags on instance '{Instance}' ({Provider}, {ErrorType})",
                        instanceName,
                        _dataCache.Name,
                        ex.GetType().Name);
                }
            }
        }

        // An in-memory Output Cache answers at once. A slow Data Cache may already have used the caller's time,
        // and skipping this step would leave this instance serving the old response.
        CancellationToken evictionToken = _httpCache is IHttpCacheReach store && store.IsShared(logDomain) == false
            ? CancellationToken.None
            : cancellationToken;

        Exception?[]? failures = null;
        int started = evictionToken.IsCancellationRequested ? 0 : tags.Count;
        if (started > 1 && _httpCache is IConcurrentHttpCacheInvalidationSink)
            (failures, started) = await EvictConcurrentAsync(tags, evictionToken).ConfigureAwait(false);

        int canceled = 0;
        for (int i = 0; i < started; i++)
        {
            if (failures is null && evictionToken.IsCancellationRequested)
            {
                started = i;
                break;
            }
            string tag = tags[i];
            Exception? error = failures is null
                ? await TryEvictAsync(tag, evictionToken).ConfigureAwait(false)
                : failures[i];
            if (error is OperationCanceledException && evictionToken.IsCancellationRequested)
            {
                canceled++;
                continue;
            }
            if (error is { } ex)
            {
                outputOk = false;
                string msg = $"OutputCache tag '{tag}': {ex.Message}";
                errors.Add(msg);
                activity?.AddEvent(new ActivityEvent("oc.invalidate.failed"));
                _logger.LogWarning("OutputCache eviction failed for domain {Domain}, tag index {TagIndex} ({ErrorType})",
                    logDomain, i, ex.GetType().Name);
            }
        }

        if (started < tags.Count || canceled > 0)
        {
            outputOk = false;
            errors.Add($"OutputCache eviction canceled: {canceled} interrupted, {tags.Count - started} not started.");
            activity?.AddEvent(new ActivityEvent("oc.invalidate.canceled"));
            _logger.LogWarning("OutputCache eviction canceled with {Interrupted} interrupted and {Skipped} unstarted tags",
                canceled, tags.Count - started);
        }

        activity?.SetTag("cache.dc.ok", dataOk);
        activity?.SetTag("cache.oc.ok", outputOk);
        if (!dataOk || !outputOk)
            activity?.SetStatus(ActivityStatusCode.Error, "One or more invalidation targets failed");

        if (dataOk && outputOk)
        {
            // Metrics domain tag must stay low-cardinality: never entity id / path.
            // scopeLabel may be "domain/entityKind/id" for entity invalidations.
            string? metricsDomain = ResolveMetricsDomain(kind, scopeLabel, domain);
            if (metricsDomain is not null)
                CacheOrchestratorMetrics.RecordInvalidate(metricsDomain, kind);
            RecordAdminInvalidation(kind, scopeLabel, domain);
        }

        ClusterPublishResult? clusterPublish = await TryPublishClusterAsync(
                kind,
                scopeLabel,
                tags,
                domain,
                entityKind,
                entityId,
                resourceIds,
                cancellationToken)
            .ConfigureAwait(false);

        if (clusterPublish is { AllSucceeded: false })
        {
            foreach (ClusterPeerPublishOutcome failure in clusterPublish.Failures)
            {
                errors.Add($"Cluster peer '{failure.PeerId}': {failure.Error ?? "publish failed"}");
            }
        }

        CacheInvalidationReach reach = ResolveReach(dataOk && outputOk, instanceNames, logDomain, clusterPublish);
        CacheInvalidationResult result = new(scopeLabel, tags, dataOk, outputOk, errors, clusterPublish) { Reach = reach };
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Cache invalidation domain={Domain} kind={Kind} entity_kind={EntityKind} tags={TagCount} dc_ok={DataOk} oc_ok={OutputOk} cluster_ok={ClusterOk} reach={Reach}",
                logDomain, kind, entityKind, tags.Count, dataOk, outputOk, clusterPublish?.AllSucceeded, reach);
        }
        if (notifyObservers)
            return await NotifyAfterAsync(observerContext, result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private CacheInvalidationReach ResolveReach(
        bool localSucceeded, string[] instanceNames, string? domain, ClusterPublishResult? clusterPublish)
    {
        if (clusterPublish is { Peers.Count: > 0 })
        {
            return localSucceeded && clusterPublish.AllSucceeded
                ? CacheInvalidationReach.Distributed
                : CacheInvalidationReach.Degraded;
        }

        // Null means that the target does not use the layer.
        bool? data = _dataCache is NullDataCacheProvider
            || (domain is not null && !_domainOptionsProvider.GetOrCreateDomainOptions(domain).DataCacheEnabled)
                ? null
                : _dataCache is IDataCacheReach dataReach && instanceNames.All(dataReach.IsShared);
        bool? output = _httpCache is IHttpCacheReach httpReach ? httpReach.IsShared(domain) : null;
        if (data != true && output != true)
            return CacheInvalidationReach.LocalOnly;
        return localSucceeded && data != false && output != false
            ? CacheInvalidationReach.Distributed
            : CacheInvalidationReach.Degraded;
    }

    private async ValueTask<Exception?> TryEvictAsync(string tag, CancellationToken cancellationToken)
    {
        try
        {
            await _httpCache.EvictByTagAsync(tag, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private async Task<(Exception?[] Failures, int Started)> EvictConcurrentAsync(
        IReadOnlyList<string> tags, CancellationToken cancellationToken)
    {
        // Synchronous stores complete inline. Remote stores overlap at most eight calls per operation.
        var failures = new Exception?[tags.Count];
        int next = -1;
        async Task DrainAsync()
        {
            int index;
            while (!cancellationToken.IsCancellationRequested && (index = Interlocked.Increment(ref next)) < tags.Count)
            {
                failures[index] = await TryEvictAsync(tags[index], cancellationToken).ConfigureAwait(false);
            }
        }

        var workers = new Task[Math.Min(8, tags.Count)];
        for (int i = 0; i < workers.Length; i++)
            workers[i] = DrainAsync();
        await Task.WhenAll(workers).ConfigureAwait(false);
        return (failures, Math.Min(next + 1, tags.Count));
    }

    private async ValueTask<ClusterPublishResult?> TryPublishClusterAsync(
        CacheInvalidationKind kind,
        string scopeLabel,
        IReadOnlyList<string> tags,
        string? domain,
        string? entityKind,
        string? entityId,
        IReadOnlyList<string>? resourceIds,
        CancellationToken cancellationToken)
    {
        if (!_clusterBus.IsEnabled || ClusterCommandScope.SuppressPublish || tags.Count == 0)
            return null;

        if (_clusterCommands is null)
            return null;

        if (kind == CacheInvalidationKind.Domain && string.IsNullOrEmpty(domain))
            domain = scopeLabel;

        InvalidateCommand command = _clusterCommands.CreateInvalidate(
            kind,
            scopeLabel,
            tags,
            domain,
            entityKind,
            entityId,
            resourceIds);

        try
        {
            ClusterPublishResult published = await _clusterBus.PublishAsync(command, cancellationToken)
                .ConfigureAwait(false);
            CacheOrchestratorMetrics.RecordClusterPublished(nameof(InvalidateCommand));
            return published;
        }
        catch (Exception ex)
        {
            CacheOrchestratorMetrics.RecordClusterPublishFailure("exception");
            _logger.LogWarning(
                "Cluster bus publish failed for domain {Domain} kind={Kind} commandId={CommandId} ({ErrorType})",
                domain, kind, command.CommandId, ex.GetType().Name);
            return new ClusterPublishResult(
            [
                new ClusterPeerPublishOutcome
                {
                    PeerId = "(bus)",
                    Succeeded = false,
                    Error = ex.Message,
                },
            ]);
        }
    }

    private void RecordAdminInvalidation(CacheInvalidationKind kind, string scopeLabel, string? domain)
    {
        if (!_adminStats.IsEnabled)
            return;

        if (kind == CacheInvalidationKind.Domain)
        {
            _adminStats.RecordInvalidation(scopeLabel);
            return;
        }

        if (kind is CacheInvalidationKind.Entity or CacheInvalidationKind.EntityKind)
        {
            int slash = scopeLabel.IndexOf('/');
            if (slash > 0)
                _adminStats.RecordInvalidation(scopeLabel[..slash]);
        }

        // Lists of one kind use a tag command but still belong to a domain. Raw tags do not.
        if (kind == CacheInvalidationKind.Tags && domain is not null)
            _adminStats.RecordInvalidation(domain);
    }

    /// <summary>
    /// Domain name for OTel <c>domain</c> label. Never uses resource ids (cardinality).
    /// Tag-only invalidations return null (no domain series).
    /// </summary>
    private static string? ResolveMetricsDomain(CacheInvalidationKind kind, string scopeLabel, string? domain)
    {
        if (!string.IsNullOrWhiteSpace(domain))
            return DomainName.Normalize(domain);

        if (kind == CacheInvalidationKind.Domain && !string.IsNullOrWhiteSpace(scopeLabel))
            return DomainName.Normalize(scopeLabel);

        if (kind is CacheInvalidationKind.Entity or CacheInvalidationKind.EntityKind)
        {
            int slash = scopeLabel.IndexOf('/');
            if (slash > 0)
                return DomainName.Normalize(scopeLabel[..slash]);
        }

        return null;
    }

    private async ValueTask NotifyBeforeAsync(CacheInvalidationContext context, CancellationToken cancellationToken)
    {
        foreach (ICacheInvalidationObserver observer in _observers)
        {
            try
            {
                await observer.OnBeforeInvalidateAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ICacheInvalidationObserver.OnBeforeInvalidateAsync failed ({Observer})", observer.GetType().Name);
            }
        }
    }

    private static CacheInvalidationOrigin ResolveInvalidationOrigin() => ClusterCommandScope.IsRemote
        ? CacheInvalidationOrigin.RemoteCluster
        : CacheInvalidationOrigin.Local;

    private async ValueTask<CacheInvalidationResult> NotifyAfterAsync(
        CacheInvalidationContext context,
        CacheInvalidationResult result,
        CancellationToken cancellationToken)
    {
        foreach (ICacheInvalidationObserver observer in _observers)
        {
            try
            {
                await observer.OnAfterInvalidateAsync(context, result, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ICacheInvalidationObserver.OnAfterInvalidateAsync failed ({Observer})", observer.GetType().Name);
                // Keep provider details out of the public result. Local eviction succeeded
                // independently of observer delivery.
                string error = $"Invalidation observer {observer.GetType().Name} failed ({ex.GetType().Name}).";
                CacheInvalidationResult original = result.BeforeObserverFailures ?? result;
                result = result.WithMessages([.. result.Errors, error], result.Warnings);
                result.BeforeObserverFailures = original;
            }
        }
        return context.Warnings.Count == 0
            ? result
            : result.WithMessages(result.Errors, [.. result.Warnings, .. context.Warnings]);
    }
}
