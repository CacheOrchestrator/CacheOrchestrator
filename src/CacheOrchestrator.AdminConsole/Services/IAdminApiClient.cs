using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.Invalidation;

namespace CacheOrchestrator.AdminConsole.Services;

/// <summary>
/// HTTP client for a single instance's Admin API.
/// </summary>
public interface IAdminApiClient
{
    /// <summary>GET health for one instance.</summary>
    Task<InstanceCallOutcome<AdminHealthDto>> GetHealthAsync(
        AdminInstanceOptions instance,
        CancellationToken cancellationToken = default);

    /// <summary>GET domain config snapshots.</summary>
    Task<InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>>> GetDomainsAsync(
        AdminInstanceOptions instance,
        CancellationToken cancellationToken = default);

    /// <summary>POST invalidate on one instance.</summary>
    Task<InstanceCallOutcome<CacheInvalidationResult>> InvalidateAsync(
        AdminInstanceOptions instance,
        AdminInvalidateRequest body,
        CancellationToken cancellationToken = default);

    /// <summary>POST version override on one instance.</summary>
    Task<InstanceCallOutcome<AdminDomainMutationResultDto>> SetVersionAsync(
        AdminInstanceOptions instance,
        string domain,
        AdminVersionRequest body,
        CancellationToken cancellationToken = default);

    /// <summary>PATCH domain settings override on one instance.</summary>
    Task<InstanceCallOutcome<AdminDomainMutationResultDto>> PatchSettingsAsync(
        AdminInstanceOptions instance,
        string domain,
        AdminSettingsPatchRequest body,
        CancellationToken cancellationToken = default);

    /// <summary>GET domain settings catalog.</summary>
    Task<InstanceCallOutcome<AdminDomainSettingsCatalogDto>> GetDomainSettingsCatalogAsync(
        AdminInstanceOptions instance,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// GET cluster bus info (<c>…/cluster/info</c>). Fails when bus receive endpoints are not mapped.
    /// </summary>
    Task<InstanceCallOutcome<AdminApiClusterInfoDto>> GetClusterInfoAsync(
        AdminInstanceOptions instance,
        CancellationToken cancellationToken = default);
}

/// <summary>Typed outcome of a Admin API call including latency metadata.</summary>
public sealed class InstanceCallOutcome<T>
{
    // Typed DTO defaults alone cannot confirm a request to set zero or false.
    internal IReadOnlySet<string>? EffectiveFields { get; init; }

    /// <summary>Configured instance id.</summary>
    public required string InstanceId { get; init; }

    /// <summary>Transport and decoding outcome. The invalidation payload reports eviction success separately.</summary>
    public bool Succeeded { get; init; }

    /// <summary>Deserialized payload, including the local invalidation result on a cluster publish conflict.</summary>
    public T? Value { get; init; }

    /// <summary>HTTP status when a response was received.</summary>
    public int? StatusCode { get; init; }

    /// <summary>Error message when failed.</summary>
    public string? Error { get; init; }

    /// <summary>Elapsed milliseconds.</summary>
    public double LatencyMs { get; init; }

    /// <summary>
    /// The origin applied the mutation before reporting a peer or local invalidation failure.
    /// </summary>
    public bool LocalApplied { get; init; }

    /// <summary>Peer failures returned with an incomplete operation.</summary>
    public IReadOnlyList<AdminApiPeerFailureDto> PeerFailures { get; init; } = [];

    /// <summary>Maps to the fan-out result DTO (without payload).</summary>
    public InstanceCallResultDto ToResultDto() =>
        new()
        {
            InstanceId = InstanceId,
            Succeeded = Succeeded,
            DomainVersions = Succeeded && Value is IReadOnlyList<AdminDomainConfigDto> domains
                ? domains.GroupBy(d => d.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Version, StringComparer.Ordinal)
                : null,
            DomainSettings = Succeeded && Value is IReadOnlyList<AdminDomainConfigDto> settings
                ? settings.GroupBy(d => d.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => Describe(g.First()), StringComparer.Ordinal)
                : null,
            LocalApplied = LocalApplied,
            StatusCode = StatusCode,
            Error = Error,
            LatencyMs = LatencyMs
        };

    // Schedule phase and last invalidation are left out: they differ between healthy instances.
    private static string Describe(AdminDomainConfigDto d) => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"Output {(d.OutputCacheEnabled ? d.OutputCacheTtlSeconds + " s" : "off")}, Data {(d.DataCacheEnabled ? d.DataCacheTtlSeconds + " s" : "off")} ({d.DataCacheInstanceName}), Client {d.ClientTtlSeconds}/{d.ClientTtlMinSeconds} s, Schedule {d.ScheduledUpdateUtc?.UtcDateTime.ToString("u") ?? "none"}");
}
