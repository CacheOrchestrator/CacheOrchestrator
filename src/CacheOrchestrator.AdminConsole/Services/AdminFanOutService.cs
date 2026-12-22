using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Invalidation;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.AdminConsole.Services;

/// <summary>
/// Orchestrates parallel fan-out to Admin APIs and aggregates results.
/// </summary>
public sealed class AdminFanOutService
{
    private readonly IAdminApiClient _client;
    private readonly AdminConsoleOptions _options;
    private readonly TimeProvider _time;
    private readonly InstanceReachabilityCache _reachability;

    public AdminFanOutService(
        IAdminApiClient client,
        IOptions<AdminConsoleOptions> options,
        InstanceReachabilityCache reachability,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(reachability);
        _client = client;
        _options = options.Value;
        _reachability = reachability;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Configured instances (copy).</summary>
    public IReadOnlyList<AdminInstanceOptions> GetConfiguredInstances() =>
        _options.Instances
            .Where(i => !string.IsNullOrWhiteSpace(i.Id) && !string.IsNullOrWhiteSpace(i.Url))
            .Select(i => new AdminInstanceOptions { Id = i.Id.Trim(), Url = i.Url.TrimEnd('/') })
            .ToArray();

    public async Task<IReadOnlyList<InstanceStatusDto>> GetInstancesAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<AdminInstanceOptions> instances = GetConfiguredInstances();
        List<InstanceCallOutcome<AdminHealthDto>> outcomes =
            await FanOutAsync(
                    instances,
                    _client.GetHealthAsync,
                    cancellationToken,
                    skipKnownDown: true)
                .ConfigureAwait(false);

        return outcomes.Select(o =>
        {
            AdminInstanceOptions cfg = instances.First(i => i.Id == o.InstanceId);
            InstanceHealthStatus status = o.Succeeded
                ? (o.Value?.Healthy == true ? InstanceHealthStatus.Healthy : InstanceHealthStatus.Degraded)
                : InstanceHealthStatus.Down;

            if (o.Succeeded)
            {
                _reachability.RecordHealth(
                    o.InstanceId,
                    status,
                    error: null,
                    o.LatencyMs,
                    o.Value?.InstanceId);
            }
            else if (!IsSkippedDownError(o.Error))
            {
                _reachability.RecordHealth(o.InstanceId, InstanceHealthStatus.Down, o.Error, o.LatencyMs, null);
            }

            return new InstanceStatusDto
            {
                Id = o.InstanceId,
                Url = cfg.Url,
                Status = status,
                ReportedInstanceId = o.Value?.InstanceId,
                EmitDiagnosticsHeaders = o.Succeeded ? o.Value?.EmitDiagnosticsHeaders : null,
                Error = o.Error,
                LatencyMs = o.LatencyMs,
                StartedAtUtc = o.Value?.StartedAtUtc,
                UptimeSeconds = o.Succeeded ? o.Value?.UptimeSeconds : null,
                // Process-lifetime health counters are not used for Console traffic (Prometheus window only).
                Requests = null
            };
        }).ToArray();
    }

    /// <summary>
    /// Instance health / connectivity overview only.
    /// Traffic counters and hints come from Prometheus (<c>/api/stats/window</c>) in the SPA.
    /// </summary>
    public async Task<OverviewDto> GetOverviewAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<InstanceStatusDto> instances = await GetInstancesAsync(cancellationToken)
            .ConfigureAwait(false);

        int down = instances.Count(i => i.Status == InstanceHealthStatus.Down);
        int degraded = instances.Count(i => i.Status == InstanceHealthStatus.Degraded);
        List<string> alerts = [];
        if (down > 0)
            alerts.Add($"{down} instance(s) down.");
        if (degraded > 0)
            alerts.Add($"{degraded} instance(s) degraded.");

        return new OverviewDto
        {
            CollectedAtUtc = _time.GetUtcNow(),
            Instances = instances,
            HealthyCount = instances.Count(i => i.Status == InstanceHealthStatus.Healthy),
            DegradedCount = degraded,
            DownCount = down,
            TotalRequests = 0,
            TotalInvalidations = 0,
            Pipeline = new AdminPipelineDto(),
            OutputCacheHitShare = null,
            FactoryShare = null,
            Alerts = alerts,
            TopDomains = [],
            TopEndpoints = [],
            DomainCount = 0,
            EndpointCount = 0,
            HintSummary = new AdminHintSummaryDto(),
            TopHints = [],
            Impact = null,
            StatsWindow = "metrics-store",
            ImpactRecent = null,
            RecentWindowLabel = null
        };
    }

    public async Task<FanOutResultDto<IReadOnlyList<AdminDomainConfigDto>>> GetDomainsAsync(
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AdminInstanceOptions> instances = GetConfiguredInstances();
        List<InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>>> outcomes =
            await FanOutAsync(
                    instances,
                    _client.GetDomainsAsync,
                    cancellationToken,
                    skipKnownDown: true)
                .ConfigureAwait(false);
        RecordDataOutcomes(outcomes);

        // Prefer first successful snapshot set (config is expected to match across instances; overlays may differ).
        IReadOnlyList<AdminDomainConfigDto>? data = outcomes
            .FirstOrDefault(o => o.Succeeded && o.Value is not null)?.Value;

        // Keep a representative configuration and expose each instance's version separately.
        if (outcomes.Count(o => o.Succeeded && o.Value is not null) > 1)
        {
            Dictionary<string, AdminDomainConfigDto> map = new(StringComparer.Ordinal);
            foreach (InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>> o in outcomes)
            {
                if (!o.Succeeded || o.Value is null)
                    continue;
                foreach (AdminDomainConfigDto d in o.Value)
                {
                    if (!map.TryAdd(d.Name, d) && d.LastInvalidationUtc > (map[d.Name].LastInvalidationUtc ?? DateTimeOffset.MinValue))
                        map[d.Name].LastInvalidationUtc = d.LastInvalidationUtc;
                }
            }

            data = map.Values.OrderBy(d => d.Name, StringComparer.Ordinal).ToArray();
        }

        return new FanOutResultDto<IReadOnlyList<AdminDomainConfigDto>>
        {
            Data = data ?? [],
            Results = outcomes.Select(o => o.ToResultDto()).ToArray()
        };
    }

    /// <summary>
    /// Probes <c>/cluster/info</c> on configured instances and recommends fan-out vs bus-distribute.
    /// </summary>
    public Task<ClusterDistributionCapabilityDto> GetDistributionCapabilityAsync(
        CancellationToken cancellationToken) =>
        ProbeDistributionAsync(GetConfiguredInstances(), cancellationToken);

    private async Task<ClusterDistributionCapabilityDto> ProbeDistributionAsync(
        IReadOnlyList<AdminInstanceOptions> all, CancellationToken cancellationToken, bool skipKnownDown = true)
    {
        List<InstanceCallOutcome<AdminApiClusterInfoDto>> outcomes =
            await FanOutAsync(
                    all,
                    _client.GetClusterInfoAsync,
                    cancellationToken,
                    skipKnownDown)
                .ConfigureAwait(false);
        // Cluster info may be missing when the bus is off — do not mark instances Down.
        // A successful probe still refreshes reachability as Up.
        foreach (InstanceCallOutcome<AdminApiClusterInfoDto> o in outcomes)
        {
            if (o.Succeeded && !IsSkippedDownError(o.Error))
                _reachability.RecordSuccess(o.InstanceId, o.Value?.InstanceId, o.LatencyMs);
        }

        var probes = outcomes.Select(o =>
        {
            // Null membership is valid for local writes, even with an enabled transport.
            bool localOnly = string.Equals(o.Value?.Membership, "Null", StringComparison.OrdinalIgnoreCase);
            bool valid = o.Succeeded && o.Value is { PeerCount: >= 0 } info
                && !string.IsNullOrWhiteSpace(info.Membership)
                && (info.Peers is null || (info.Peers.Count == info.PeerCount && info.Peers.All(p => p is not null)))
                && (!localOnly || info.PeerCount == 0);
            return new InstanceClusterProbeDto
            {
                Id = o.InstanceId,
                Succeeded = valid,
                BusEnabled = o.Succeeded && o.Value?.BusEnabled == true,
                Membership = o.Value?.Membership,
                PeerCount = o.Succeeded ? o.Value?.PeerCount : null,
                Error = o.Error
            };
        }).ToList();

        // Even static membership can reload between this probe and publication.
        // Confirm every configured address directly when there is more than one.
        InstanceClusterProbeDto? preferred = probes is [{ Succeeded: true, BusEnabled: true } origin]
            && !string.Equals(origin.Membership, "Null", StringComparison.OrdinalIgnoreCase) ? origin : null;
        bool busAvailable = preferred is not null;
        bool discoveryUnavailable = !busAvailable && outcomes.Any(o =>
            o.StatusCode == StatusCodes.Status503ServiceUnavailable
            || (probes.Count == 1 && !probes[0].Succeeded));

        return new ClusterDistributionCapabilityDto
        {
            BusAvailable = busAvailable,
            DiscoveryUnavailable = discoveryUnavailable,
            PreferredBusOriginId = preferred?.Id,
            RecommendedMode = busAvailable ? DistributionModes.BusDistribute : DistributionModes.FanOut,
            Summary = busAvailable
                ? $"Cluster bus available — prefer single origin ({preferred!.Id}) with distribute:true (peers apply via bus)."
                : discoveryUnavailable
                ? "Cluster discovery unavailable. Direct fan-out can only confirm configured instances."
                : "The Console will contact each configured target directly.",
            Instances = probes
        };
    }

    public async Task<FanOutResultDto<object?>> InvalidateAsync(
        AdminConsoleInvalidateRequest request,
        CancellationToken cancellationToken)
    {
        AdminConsoleWriteValidators.Validate(request);
        WriteDistributionPlan plan = await PlanWriteDistributionAsync(cancellationToken)
            .ConfigureAwait(false);

        AdminInvalidateRequest body = new()
        {
            Scope = request.Scope,
            Domain = request.Domain,
            EntityKind = request.EntityKind,
            EntityId = request.EntityId,
            Tags = request.Tags,
            Distribute = plan.Distribute
        };

        List<InstanceCallOutcome<CacheInvalidationResult>> outcomes =
            await FanOutAsync(
                    plan.Targets,
                    (inst, ct) => _client.InvalidateAsync(inst, body, ct),
                    cancellationToken,
                    skipKnownDown: false)
                .ConfigureAwait(false);
        RecordDataOutcomes(outcomes);

        return new FanOutResultDto<object?>
        {
            Data = null,
            Results = ExpandWriteResults(outcomes, plan.DiscoveryUnavailable, plan.Distribute),
            DistributionMode = plan.Mode,
            DistributionSummary = plan.Summary,
            BusOriginInstanceId = plan.BusOriginInstanceId,
            Distribute = plan.Distribute
        }.WithWriteOutcome();
    }

    public async Task<FanOutResultDto<object?>> SetVersionAsync(
        string domain,
        AdminConsoleVersionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        AdminConsoleWriteValidators.Validate(request);
        WriteDistributionPlan plan = await PlanWriteDistributionAsync(cancellationToken)
            .ConfigureAwait(false);

        AdminVersionRequest body = new()
        {
            Version = string.IsNullOrWhiteSpace(request.Version)
                ? $"rt-{Guid.NewGuid():N}"
                : request.Version,
            Distribute = plan.Distribute
        };

        List<InstanceCallOutcome<AdminDomainMutationResultDto>> outcomes =
            await FanOutAsync(
                    plan.Targets,
                    (inst, ct) => _client.SetVersionAsync(inst, domain, body, ct),
                    cancellationToken,
                    skipKnownDown: false)
                .ConfigureAwait(false);
        ConfirmMutations(outcomes, domain, body.Version);
        RecordDataOutcomes(outcomes);

        return new FanOutResultDto<object?>
        {
            Data = outcomes.FirstOrDefault(o => o.LocalApplied && o.Value is not null)?.Value
                ?? outcomes.FirstOrDefault(o => o.Succeeded)?.Value,
            Results = ExpandWriteResults(outcomes, plan.DiscoveryUnavailable, plan.Distribute),
            DistributionMode = plan.Mode,
            DistributionSummary = plan.Summary,
            BusOriginInstanceId = plan.BusOriginInstanceId,
            Distribute = plan.Distribute
        }.WithWriteOutcome();
    }

    /// <summary>GET domain-settings catalog from the first healthy instance.</summary>
    public async Task<AdminDomainSettingsCatalogDto> GetDomainSettingsCatalogAsync(
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AdminInstanceOptions> targets = GetConfiguredInstances();
        foreach (AdminInstanceOptions inst in targets)
        {
            InstanceCallOutcome<AdminDomainSettingsCatalogDto> outcome =
                await _client.GetDomainSettingsCatalogAsync(inst, cancellationToken).ConfigureAwait(false);
            if (outcome.Succeeded && outcome.Value is not null)
                return outcome.Value;
        }

        // An unreachable peer's installed packages and settings cannot be inferred locally.
        return new AdminDomainSettingsCatalogDto
        {
            Settings = [],
        };
    }

    public async Task<FanOutResultDto<object?>> PatchSettingsAsync(
        string domain,
        AdminConsoleSettingsPatchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        AdminConsoleWriteValidators.Validate(request);
        WriteDistributionPlan plan = await PlanWriteDistributionAsync(cancellationToken)
            .ConfigureAwait(false);

        AdminSettingsPatchRequest body = new()
        {
            Settings = request.Settings,
            Distribute = plan.Distribute,
            ApplyImmediately = request.ApplyImmediately,
        };

        List<InstanceCallOutcome<AdminDomainMutationResultDto>> outcomes =
            await FanOutAsync(
                    plan.Targets,
                    (inst, ct) => _client.PatchSettingsAsync(inst, domain, body, ct),
                    cancellationToken,
                    skipKnownDown: false)
                .ConfigureAwait(false);
        ConfirmMutations(outcomes, domain, null, body.Settings);
        RecordDataOutcomes(outcomes);

        return new FanOutResultDto<object?>
        {
            Data = outcomes.FirstOrDefault(o => o.LocalApplied && o.Value is not null)?.Value
                ?? outcomes.FirstOrDefault(o => o.Succeeded)?.Value,
            Results = ExpandWriteResults(outcomes, plan.DiscoveryUnavailable, plan.Distribute),
            DistributionMode = plan.Mode,
            DistributionSummary = plan.Summary,
            BusOriginInstanceId = plan.BusOriginInstanceId,
            Distribute = plan.Distribute
        }.WithWriteOutcome();
    }

    private static void ConfirmMutations(List<InstanceCallOutcome<AdminDomainMutationResultDto>> outcomes,
        string domain, string? version, IReadOnlyDictionary<string, JsonElement>? settings = null)
    {
        string expected = DomainName.Normalize(domain);
        for (int i = 0; i < outcomes.Count; i++)
        {
            InstanceCallOutcome<AdminDomainMutationResultDto> outcome = outcomes[i];
            if (!outcome.Succeeded)
                continue;

            if (outcome.Value is { Effective: { } effective } result
                && result.Domain == expected && effective.Name == expected
                && !string.IsNullOrWhiteSpace(effective.Version)
                && (string.IsNullOrWhiteSpace(version) || effective.Version == version.Trim())
                && (settings is null || settings.All(pair => Matches(effective, outcome.EffectiveFields, pair.Key, pair.Value))))
            {
                continue;
            }

            outcomes[i] = new InstanceCallOutcome<AdminDomainMutationResultDto>
            {
                InstanceId = outcome.InstanceId,
                StatusCode = outcome.StatusCode,
                Error = "Missing or inconsistent domain mutation confirmation.",
                LatencyMs = outcome.LatencyMs
            };
        }
    }

    private static bool Matches(AdminDomainConfigDto effective, IReadOnlySet<string>? fields, string key, JsonElement requested)
    {
        bool Seconds(int value) => int.TryParse(requested.ToString(), out int seconds) && seconds == value;
        bool Enabled(bool value) => bool.TryParse(requested.ToString(), out bool enabled) && enabled == value;

        // Only fields represented by the management snapshot can be independently confirmed.
        return key.ToLowerInvariant() switch
        {
            "outputcache.enabled" => fields?.Contains(nameof(effective.OutputCacheEnabled)) != false
                && Enabled(effective.OutputCacheEnabled),
            "datacache.enabled" => fields?.Contains(nameof(effective.DataCacheEnabled)) != false
                && Enabled(effective.DataCacheEnabled),
            "outputcache.ttlseconds" => fields?.Contains(nameof(effective.OutputCacheTtlSeconds)) != false
                && Seconds(effective.OutputCacheTtlSeconds),
            "datacache.ttlseconds" => fields?.Contains(nameof(effective.DataCacheTtlSeconds)) != false
                && Seconds(effective.DataCacheTtlSeconds),
            "clientcache.ttlseconds" => fields?.Contains(nameof(effective.ClientTtlSeconds)) != false
                && Seconds(effective.ClientTtlSeconds),
            "clientcache.ttlminseconds" => fields?.Contains(nameof(effective.ClientTtlMinSeconds)) != false
                && Seconds(effective.ClientTtlMinSeconds),
            "clientcache.scheduledupdateutc" => fields?.Contains(nameof(effective.ScheduledUpdateUtc)) != false
                && requested.ValueKind == JsonValueKind.String
                && requested.TryGetDateTimeOffset(out DateTimeOffset date) && date == effective.ScheduledUpdateUtc,
            _ => true
        };
    }

    private static string? InvalidationError(CacheInvalidationResult? result) => result switch
    {
        null => "Invalidation result missing.",
        { IsSkipped: true } => "Invalidation skipped.",
        { Succeeded: true } => null,
        { DataCacheSucceeded: true } => "Output Cache invalidation failed.",
        { OutputSucceeded: true } => "Data Cache invalidation failed.",
        _ => "Data Cache and Output Cache invalidation failed."
    };

    /// <summary>Expands Admin API outcomes (including bus peer failures) into Console result rows.</summary>
    public static IReadOnlyList<InstanceCallResultDto> ExpandWriteResults<T>(
        IEnumerable<InstanceCallOutcome<T>> outcomes) => ExpandWriteResults(outcomes, discoveryUnavailable: false);

    private static IReadOnlyList<InstanceCallResultDto> ExpandWriteResults<T>(
        IEnumerable<InstanceCallOutcome<T>> outcomes, bool discoveryUnavailable, bool distribute = false)
    {
        List<InstanceCallResultDto> results = [];
        foreach (InstanceCallOutcome<T> o in outcomes)
        {
            if (distribute && o.Succeeded && o.Value is not null)
            {
                bool confirmed = o.Value switch
                {
                    AdminDomainMutationResultDto mutation => mutation.ClusterPublish?.AllSucceeded == true,
                    CacheInvalidationResult eviction => eviction.ClusterPublish?.AllSucceeded == true,
                    _ => false
                };
                if (!confirmed)
                {
                    results.Add(new InstanceCallResultDto
                    {
                        InstanceId = "(distribution)",
                        Succeeded = false,
                        Error = "The origin did not confirm delivery to the cluster."
                    });
                }
            }

            // A reachable origin may have failed to evict one or both cache layers.
            bool peerFailure = o.LocalApplied && o.PeerFailures.Count > 0;
            string? localError = o.LocalApplied && o.StatusCode == StatusCodes.Status503ServiceUnavailable
                ? o.Error
                : (o.Succeeded || peerFailure) && typeof(T) == typeof(CacheInvalidationResult)
                    ? InvalidationError(o.Value as CacheInvalidationResult)
                    : null;
            if (o.Value is AdminDomainMutationResultDto { LocalInvalidationErrors.Count: > 0 } mutationResult)
                localError = string.Join(", ", mutationResult.LocalInvalidationErrors);
            if (peerFailure || localError is not null)
            {
                results.Add(new InstanceCallResultDto
                {
                    InstanceId = o.InstanceId,
                    Succeeded = localError is null,
                    LocalApplied = o.LocalApplied || (o.Succeeded && o.Value is AdminDomainMutationResultDto),
                    StatusCode = o.StatusCode,
                    Error = localError ?? "Applied locally; peer publish incomplete.",
                    LatencyMs = o.LatencyMs,
                });

                foreach (AdminApiPeerFailureDto peer in o.PeerFailures)
                {
                    string peerId = peer.PeerId!.Trim();
                    results.Add(new InstanceCallResultDto
                    {
                        InstanceId = peerId,
                        Succeeded = false,
                        StatusCode = null,
                        Error = string.IsNullOrWhiteSpace(peer.Error)
                            ? $"Peer publish failed (via bus from '{o.InstanceId}')."
                            : peer.Error.Trim(),
                        LatencyMs = o.LatencyMs,
                    });
                }

                continue;
            }

            results.Add(o.ToResultDto());
        }

        if (discoveryUnavailable)
        {
            results.Add(new InstanceCallResultDto
            {
                InstanceId = "(discovery)",
                Succeeded = false,
                StatusCode = StatusCodes.Status503ServiceUnavailable,
                Error = "Cluster discovery unavailable. Delivery beyond the configured instances is unconfirmed."
            });
        }

        return results;
    }

    /// <summary>
    /// A single configured origin may distribute by bus. Multiple targets receive direct writes.
    /// </summary>
    private async Task<WriteDistributionPlan> PlanWriteDistributionAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<AdminInstanceOptions> all = GetConfiguredInstances();
        // A single origin decides between bus and local delivery, so a cached outage must not hide its bus.
        ClusterDistributionCapabilityDto capability =
            await ProbeDistributionAsync(all, cancellationToken, skipKnownDown: all.Count > 1).ConfigureAwait(false);

        if (capability.BusAvailable)
        {
            return new WriteDistributionPlan(
                Targets: all,
                Distribute: true,
                Mode: DistributionModes.BusDistribute,
                BusOriginInstanceId: all[0].Id,
                Summary: capability.Summary);
        }

        string ids = string.Join(", ", all.Select(t => t.Id));
        return new WriteDistributionPlan(
            Targets: all,
            Distribute: false,
            Mode: DistributionModes.FanOut,
            BusOriginInstanceId: null,
            Summary: capability.DiscoveryUnavailable
                ? capability.Summary
                : $"fan-out to {all.Count} instance(s) [{ids}] with distribute:false (each process applies locally).",
            DiscoveryUnavailable: capability.DiscoveryUnavailable);
    }

    private sealed record WriteDistributionPlan(
        IReadOnlyList<AdminInstanceOptions> Targets,
        bool Distribute,
        string Mode,
        string? BusOriginInstanceId,
        string Summary,
        bool DiscoveryUnavailable = false);

    /// <summary>
    /// Parallel fan-out. When <paramref name="skipKnownDown"/> is true, instances marked Down
    /// within the re-probe window return a failed outcome immediately (no HTTP / no timeout wait).
    /// Writes always contact every instance: one that has just recovered would otherwise miss the change.
    /// </summary>
    private async Task<List<InstanceCallOutcome<T>>> FanOutAsync<T>(
        IReadOnlyList<AdminInstanceOptions> instances,
        Func<AdminInstanceOptions, CancellationToken, Task<InstanceCallOutcome<T>>> call,
        CancellationToken cancellationToken,
        bool skipKnownDown = true)
    {
        if (instances.Count == 0)
            return [];

        int parallelism = Math.Clamp(_options.Parallelism, 1, 64);
        using SemaphoreSlim gate = new(parallelism, parallelism);
        List<Task<InstanceCallOutcome<T>>> tasks = new(instances.Count);

        foreach (AdminInstanceOptions instance in instances)
        {
            if (skipKnownDown && _reachability.ShouldSkipUnreachable(instance.Id))
            {
                CachedInstanceHealth? cached = _reachability.TryGetSkippedDown(instance.Id);
                tasks.Add(Task.FromResult(new InstanceCallOutcome<T>
                {
                    InstanceId = instance.Id,
                    Succeeded = false,
                    Error = cached?.Error is { Length: > 0 } err
                        ? $"Skipped (instance down): {err}"
                        : "Skipped (instance down; will re-probe shortly).",
                    LatencyMs = 0
                }));
                continue;
            }

            tasks.Add(RunOneAsync(instance, call, gate, cancellationToken));
        }

        InstanceCallOutcome<T>[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.ToList();
    }

    private static async Task<InstanceCallOutcome<T>> RunOneAsync<T>(
        AdminInstanceOptions instance,
        Func<AdminInstanceOptions, CancellationToken, Task<InstanceCallOutcome<T>>> call,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await call(instance, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private void RecordDataOutcomes<T>(IEnumerable<InstanceCallOutcome<T>> outcomes)
    {
        foreach (InstanceCallOutcome<T> o in outcomes)
        {
            if (IsSkippedDownError(o.Error))
                continue;
            // A rejected write or inconsistent receipt still proves HTTP reachability.
            if (o.Succeeded || o.LocalApplied || o.StatusCode is >= 100 and < 500)
                _reachability.RecordSuccess(o.InstanceId, latencyMs: o.LatencyMs);
            else
                _reachability.RecordFailure(o.InstanceId, o.Error, o.LatencyMs);
        }
    }

    private static bool IsSkippedDownError(string? error) =>
        error is not null && error.StartsWith("Skipped (instance down", StringComparison.Ordinal);
}
