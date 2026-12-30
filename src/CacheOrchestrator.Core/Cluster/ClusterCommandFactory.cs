using CacheOrchestrator.Configuration;
using CacheOrchestrator.Invalidation;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.Cluster;

/// <summary>
/// Builds stamped cluster commands for origin publish (invalidator / Admin distribute).
/// </summary>
internal sealed class ClusterCommandFactory
{
    private readonly IInstanceIdProvider _instanceId;
    private readonly IOptionsMonitor<CacheOrchestratorOptions> _options;

    // Last version or setting mutation applied here, local or remote. Instances apply commands in arrival
    // order, so two concurrent writers would otherwise end on different values. Bounded by domains x settings.
    private readonly Dictionary<string, (DateTimeOffset At, string Origin)> _lastMutation = new(StringComparer.Ordinal);

    /// <summary>Hold while stamping and applying a version or settings mutation.</summary>
    public object MutationGate { get; } = new();

    public ClusterCommandFactory(
        IInstanceIdProvider instanceId,
        IOptionsMonitor<CacheOrchestratorOptions> options)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        ArgumentNullException.ThrowIfNull(options);
        _instanceId = instanceId;
        _options = options;
    }

    public InvalidateCommand CreateInvalidate(
        CacheInvalidationKind kind,
        string scopeLabel,
        IReadOnlyList<string> tags,
        string? domain,
        string? entityKind,
        string? entityId,
        IReadOnlyList<string>? resourceIds) =>
        new()
        {
            CommandId = Guid.NewGuid(),
            OriginInstanceId = _instanceId.InstanceId,
            Namespace = _options.CurrentValue.Namespace ?? string.Empty,
            TimestampUtc = DateTimeOffset.UtcNow,
            Kind = kind,
            Scope = scopeLabel,
            Tags = tags is string[] arr ? arr : [.. tags],
            Domain = domain,
            EntityKind = entityKind,
            EntityId = entityId,
            ResourceIds = resourceIds
        };

    public static string VersionKey(string domain) => "v\n" + domain;

    public static string SettingKey(string domain, string settingId) => "s\n" + domain + "\n" + settingId;

    /// <summary>
    /// Stamps a local mutation later than everything applied for <paramref name="keys"/>, so peers that
    /// already hold a mutation from a host with a faster clock still accept this one.
    /// Call under <see cref="MutationGate"/>.
    /// </summary>
    public DateTimeOffset StampLocal(IEnumerable<string> keys)
    {
        DateTimeOffset at = DateTimeOffset.UtcNow;
        string[] all = [.. keys];
        foreach (string key in all)
        {
            if (_lastMutation.TryGetValue(key, out (DateTimeOffset At, string Origin) last) && last.At >= at)
                at = last.At.AddTicks(1);
        }

        foreach (string key in all)
            _lastMutation[key] = (at, _instanceId.InstanceId);
        return at;
    }

    /// <summary>
    /// Records a remote mutation. Returns <see langword="false"/> when a later one was already applied;
    /// the origin ID breaks a timestamp tie so every instance picks the same winner. An equal stamp is a
    /// retry of the same command. Call under <see cref="MutationGate"/>.
    /// </summary>
    public bool TryAdvance(string key, DateTimeOffset at, string origin)
    {
        if (_lastMutation.TryGetValue(key, out (DateTimeOffset At, string Origin) last)
            && (at < last.At || (at == last.At && string.CompareOrdinal(origin, last.Origin) < 0)))
        {
            return false;
        }

        _lastMutation[key] = (at, origin);
        return true;
    }

    public VersionBumpCommand CreateVersionBump(string domain, string version, DateTimeOffset? timestampUtc = null) =>
        new()
        {
            CommandId = Guid.NewGuid(),
            OriginInstanceId = _instanceId.InstanceId,
            Namespace = _options.CurrentValue.Namespace ?? string.Empty,
            TimestampUtc = timestampUtc ?? DateTimeOffset.UtcNow,
            Domain = domain,
            Version = version
        };

    public SettingsPatchCommand CreateSettingsPatch(
        string domain,
        Dictionary<string, System.Text.Json.JsonElement> settings,
        bool applyImmediately,
        DateTimeOffset? timestampUtc = null) =>
        new()
        {
            CommandId = Guid.NewGuid(),
            OriginInstanceId = _instanceId.InstanceId,
            Namespace = _options.CurrentValue.Namespace ?? string.Empty,
            TimestampUtc = timestampUtc ?? DateTimeOffset.UtcNow,
            Domain = domain,
            Settings = settings,
            ApplyImmediately = applyImmediately
        };
}
