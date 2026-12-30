using CacheOrchestrator.Cluster;
using CacheOrchestrator.Diagnostics;
using CacheOrchestrator.Invalidation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CacheOrchestrator.HttpBus;

/// <summary>
/// Publishes cluster commands to peers over HTTP (<c>POST {base}{prefix}/cluster/apply</c>).
/// </summary>
internal sealed class HttpClusterCommandBus : IClusterCommandBus
{
    /// <summary>Named <see cref="HttpClient"/> for peer command delivery.</summary>
    public const string HttpClientName = "CacheOrchestrator.ClusterBus";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IClusterMembership _membership;
    private readonly IInstanceIdProvider _instanceId;
    private readonly IOptionsMonitor<HttpBusOptions> _options;
    private readonly ILogger<HttpClusterCommandBus> _logger;

    // A peer that timed out or refused the connection. It is reported as failed without a call until the
    // time passes, so one dead peer costs one timeout, not one per command. Keyed by base URL.
    private readonly ConcurrentDictionary<string, long> _unreachableUntil = new(StringComparer.Ordinal);

    /// <summary>How long an unreachable peer is skipped.</summary>
    internal TimeSpan UnreachablePeerSkip { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Initializes a new instance of the <see cref="HttpClusterCommandBus"/> class.
    /// </summary>
    public HttpClusterCommandBus(
        IHttpClientFactory httpClientFactory,
        IClusterMembership membership,
        IInstanceIdProvider instanceId,
        IOptionsMonitor<HttpBusOptions> options,
        ILogger<HttpClusterCommandBus> logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(membership);
        ArgumentNullException.ThrowIfNull(instanceId);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _httpClientFactory = httpClientFactory;
        _membership = membership;
        _instanceId = instanceId;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsEnabled => _options.CurrentValue.Cluster.Bus.Enabled;

    /// <inheritdoc />
    public async Task<ClusterPublishResult> PublishAsync(ClusterCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        cancellationToken.ThrowIfCancellationRequested();
        HttpBusOptions options = _options.CurrentValue;
        HttpBusTransportOptions bus = options.Cluster.Bus;
        // The caller can already have applied the command when configuration reloads.
        if (!bus.Enabled)
        {
            return new ClusterPublishResult(
                [new ClusterPeerPublishOutcome { PeerId = "(bus)", Error = "Cluster bus disabled before publication." }]);
        }

        int timeoutMs = Math.Clamp(bus.PeerTimeoutMs, 100, 120_000);
        int parallelism = Math.Clamp(bus.MaxParallelism, 1, 64);

        IReadOnlyList<ClusterPeer> peers;
        try
        {
            peers = await _membership.GetPeersAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ClusterPublishResult(
                [new ClusterPeerPublishOutcome { PeerId = "(discovery)", Succeeded = false, Error = ex.Message }]);
        }

        // Discovery labels are positional. Only the receiver can identify a self-delivery
        // by comparing the command's origin with its actual instance ID.
        bool syntheticIds = _membership is ServiceDiscoveryClusterMembership;
        string selfId = _instanceId.InstanceId;

        List<ClusterPeer> targets = [];
        foreach (ClusterPeer peer in peers)
        {
            if (!syntheticIds && string.Equals(peer.Id, selfId, StringComparison.Ordinal))
                continue;
            targets.Add(peer);
        }

        if (targets.Count == 0)
        {
            _logger.LogDebug(
                "Cluster bus publish {CommandId}: no peers (membership={Kind})",
                command.CommandId,
                _membership.Kind);
            return ClusterPublishResult.Empty;
        }

        string routePrefix = ResolveRoutePrefix(options);
        string? apiKey = ResolveApiKey(options);
        HttpClient client = _httpClientFactory.CreateClient(HttpClientName);

        using SemaphoreSlim gate = new(parallelism, parallelism);
        var tasks = new Task<(ClusterPeerPublishOutcome Outcome, bool OriginIsSelf)>[targets.Count];
        for (int i = 0; i < targets.Count; i++)
        {
            ClusterPeer peer = targets[i];
            tasks[i] = PublishToPeerAsync(client, peer, routePrefix, apiKey, command, timeoutMs, gate, cancellationToken);
        }

        (ClusterPeerPublishOutcome Outcome, bool OriginIsSelf)[] results = await Task.WhenAll(tasks).ConfigureAwait(false);

        // "origin-is-self" means the peer evicted nothing. A listed peer is never this instance, and a
        // discovered set holds this instance once, so anything beyond that is another host with our ID.
        int selfReplies = results.Count(static result => result.OriginIsSelf);
        bool duplicateId = selfReplies > (syntheticIds ? 1 : 0);
        var outcomes = new ClusterPeerPublishOutcome[results.Length];
        for (int i = 0; i < results.Length; i++)
        {
            outcomes[i] = results[i].Outcome;
            if (!duplicateId || !results[i].OriginIsSelf)
                continue;

            CacheOrchestratorMetrics.RecordClusterPublishFailure("duplicate_instance_id");
            _logger.LogWarning(
                "Cluster bus peer {PeerId} reports the same InstanceId '{InstanceId}' as this instance and ignored command {CommandId}. " +
                "Cache:InstanceId must be unique per instance.",
                outcomes[i].PeerId, selfId, command.CommandId);
            outcomes[i] = new ClusterPeerPublishOutcome
            {
                PeerId = outcomes[i].PeerId,
                Succeeded = false,
                Error = $"Peer has the same InstanceId '{selfId}'; the command was not applied."
            };
        }

        return new ClusterPublishResult(outcomes);
    }

    private async Task<(ClusterPeerPublishOutcome Outcome, bool OriginIsSelf)> PublishToPeerAsync(
        HttpClient client,
        ClusterPeer peer,
        string routePrefix,
        string? apiKey,
        ClusterCommand command,
        int timeoutMs,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        string peerKey = peer.BaseUrl.AbsoluteUri;
        if (_unreachableUntil.TryGetValue(peerKey, out long until))
        {
            if (Environment.TickCount64 < until)
            {
                CacheOrchestratorMetrics.RecordClusterPublishFailure("unreachable_skipped");
                return (new ClusterPeerPublishOutcome
                {
                    PeerId = peer.Id,
                    Succeeded = false,
                    Error = "Peer was unreachable moments ago; delivery skipped."
                }, false);
            }

            _unreachableUntil.TryRemove(peerKey, out _);
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(timeoutMs);

            Uri applyUri = BuildApplyUri(peer.BaseUrl, routePrefix);
            using HttpRequestMessage request = new(HttpMethod.Post, applyUri);
            var envelope = ClusterCommandEnvelopeV1.FromCommand(command);
            request.Content = JsonContent.Create(envelope, options: JsonOptions);
            if (!string.IsNullOrEmpty(apiKey))
                request.Headers.TryAddWithoutValidation(ClusterEndpointAuth.HeaderName, apiKey);

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                JsonElement payload = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, linked.Token)
                    .ConfigureAwait(false);
                Receipt? receipt = HasUniqueProperties(payload) ? payload.Deserialize<Receipt>(JsonOptions) : null;
                if (receipt is null || !receipt.Confirms(command))
                {
                    CacheOrchestratorMetrics.RecordClusterPublishFailure("invalid_receipt");
                    return (new ClusterPeerPublishOutcome { PeerId = peer.Id, Succeeded = false, Error = "Invalid cluster acknowledgement." }, false);
                }
                if (receipt.ObserverWarningCount is > 0)
                {
                    _logger.LogWarning(
                        "Peer {PeerId} confirmed invalidation {CommandId} with {ObserverWarningCount} observer warnings",
                        peer.Id, command.CommandId, receipt.ObserverWarningCount);
                }
                return (new ClusterPeerPublishOutcome { PeerId = peer.Id, Succeeded = true }, receipt.IsOriginIsSelf);
            }

            CacheOrchestratorMetrics.RecordClusterPublishFailure("http_status");
            string error = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".Trim();
            _logger.LogWarning(
                "Cluster bus peer {PeerId} returned {StatusCode} for command {CommandId}",
                peer.Id,
                (int)response.StatusCode,
                command.CommandId);
            return (new ClusterPeerPublishOutcome { PeerId = peer.Id, Succeeded = false, Error = error }, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CacheOrchestratorMetrics.RecordClusterPublishFailure("timeout");
            string error = $"Timed out after {timeoutMs}ms";
            _logger.LogWarning(
                "Cluster bus peer {PeerId} timed out for command {CommandId} (timeoutMs={TimeoutMs})",
                peer.Id,
                command.CommandId,
                timeoutMs);
            MarkUnreachable(peerKey);
            return (new ClusterPeerPublishOutcome { PeerId = peer.Id, Succeeded = false, Error = error }, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            CacheOrchestratorMetrics.RecordClusterPublishFailure("transport");
            _logger.LogWarning(
                ex,
                "Cluster bus peer {PeerId} failed for command {CommandId}",
                peer.Id,
                command.CommandId);
            if (ex is HttpRequestException)
                MarkUnreachable(peerKey);
            return (new ClusterPeerPublishOutcome { PeerId = peer.Id, Succeeded = false, Error = ex.Message }, false);
        }
        finally
        {
            gate.Release();
        }
    }

    private void MarkUnreachable(string peerKey)
    {
        long now = Environment.TickCount64;
        // Discovered addresses change over time; drop the ones whose pause has ended.
        if (_unreachableUntil.Count >= 256)
        {
            foreach ((string key, long until) in _unreachableUntil)
            {
                if (until <= now)
                    _unreachableUntil.TryRemove(key, out _);
            }
        }

        _unreachableUntil[peerKey] = now + (long)UnreachablePeerSkip.TotalMilliseconds;
    }

    // Check before case-insensitive binding can overwrite a negative acknowledgement.
    private static bool HasUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            return element.EnumerateArray().All(HasUniqueProperties);
        if (element.ValueKind != JsonValueKind.Object)
            return true;

        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!names.Add(property.Name) || !HasUniqueProperties(property.Value))
                return false;
        }
        return true;
    }

    private sealed record InvalidationReceipt(
        bool? Succeeded, bool? DataCacheSucceeded, bool? OutputSucceeded, bool? IsSkipped,
        string[]? Errors, InvalidationReceipt?[]? Parts, JsonElement Scope, JsonElement Tags)
    {
        public bool Confirms(ClusterCommand command)
        {
            if (Succeeded == false || DataCacheSucceeded == false || OutputSucceeded == false
                || IsSkipped == true || Errors is { Length: > 0 })
            {
                return false;
            }

            if (command is InvalidateCommand target)
            {
                // Older acknowledgements can omit the target. An explicit one must agree.
                if (Scope.ValueKind != JsonValueKind.Undefined
                    && (Scope.ValueKind != JsonValueKind.String || !MatchesScope(target, Scope.GetString())))
                {
                    return false;
                }
                if (Tags.ValueKind != JsonValueKind.Undefined
                    && (Tags.ValueKind != JsonValueKind.Array
                        || Tags.EnumerateArray().Any(tag => tag.ValueKind != JsonValueKind.String)
                        || !target.Tags.ToHashSet(StringComparer.Ordinal)
                            .SetEquals(Tags.EnumerateArray().Select(tag => tag.GetString()!))))
                {
                    return false;
                }
            }

            return Parts is null || Parts.All(part => part is not null && part.Confirms(command));
        }

        private static bool MatchesScope(InvalidateCommand target, string? scope)
        {
            if (target.Scope == scope)
                return true;

            // DefaultClusterCommandHandler replays a one-element batch as a single entity.
            return target.Kind == CacheInvalidationKind.Entity && target.ResourceIds is [var id]
                && (string.IsNullOrWhiteSpace(target.EntityId) || target.EntityId == id)
                && scope == $"{target.Domain}/{target.EntityKind}/{id}";
        }
    }

    private sealed record Receipt(
        string? Status, bool? Applied, bool? Succeeded, string? Reason, Guid? CommandId, string? CommandType,
        bool? LocalMutationApplied, string[]? Errors, InvalidationReceipt? Invalidation, int? ObserverWarningCount)
    {
        /// <summary>The receiver has the origin's instance ID and applied nothing.</summary>
        public bool IsOriginIsSelf => Status is null && Applied != true && Succeeded is null && Reason == "origin-is-self";

        public bool Confirms(ClusterCommand command)
        {
            if ((CommandId.HasValue && CommandId != command.CommandId)
                || (CommandType is not null && CommandType != command.GetType().Name)
                || Errors is { Length: > 0 } || Invalidation?.Confirms(command) == false)
            {
                return false;
            }

            if (ObserverWarningCount.HasValue
                && (ObserverWarningCount <= 0 || command is not InvalidateCommand
                    || CommandId is null || CommandType is null
                    || Invalidation is not { Succeeded: true, DataCacheSucceeded: true, OutputSucceeded: true }
                    || Invalidation.Scope.ValueKind != JsonValueKind.String || Invalidation.Tags.ValueKind != JsonValueKind.Array))
            {
                return false;
            }

            // Older hosts could omit applied=false when suppressing default values.
            if (Status is null && Applied != true && Succeeded is null)
                return IsOriginIsSelf && LocalMutationApplied != true && Invalidation is null;

            if (command is not InvalidateCommand && LocalMutationApplied == false)
                return false;

            return (Status, Applied, Succeeded) switch
            {
                ("Applied", true, true) => string.IsNullOrEmpty(Reason),
                ("AlreadyApplied", false or null, true) => Reason is null or "already-applied",
                _ => false
            };
        }
    }

    internal static Uri BuildApplyUri(Uri baseUrl, string routePrefix)
    {
        string baseStr = baseUrl.ToString().TrimEnd('/');
        string prefix = routePrefix.TrimEnd('/');
        if (!prefix.StartsWith('/'))
            prefix = "/" + prefix;
        return new Uri(baseStr + prefix + "/cluster/apply", UriKind.Absolute);
    }

    internal static string ResolveRoutePrefix(HttpBusOptions options)
    {
        string? prefix = options.Admin.RoutePrefix;
        return string.IsNullOrWhiteSpace(prefix) ? "/cache-admin/local" : prefix.TrimEnd('/');
    }

    internal static string? ResolveApiKey(HttpBusOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Cluster.Bus.ApiKey))
            return options.Cluster.Bus.ApiKey;
        if (!string.IsNullOrWhiteSpace(options.Admin.ApiKey))
            return options.Admin.ApiKey;
        return null;
    }
}
