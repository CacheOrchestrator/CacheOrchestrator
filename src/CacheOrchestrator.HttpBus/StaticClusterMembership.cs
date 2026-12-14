using CacheOrchestrator.Cluster;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.HttpBus;

/// <summary>
/// Membership from <c>Cache:Cluster:Bus:Static:Instances</c>.
/// </summary>
internal sealed class StaticClusterMembership : IClusterMembership
{
    private readonly IOptionsMonitor<HttpBusOptions> _options;
    private readonly ILogger<StaticClusterMembership>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StaticClusterMembership"/> class.
    /// </summary>
    public StaticClusterMembership(IOptionsMonitor<HttpBusOptions> options, ILogger<StaticClusterMembership>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Kind => "Static";

    /// <inheritdoc />
    public Task<IReadOnlyList<ClusterPeer>> GetPeersAsync(CancellationToken cancellationToken = default)
    {
        HttpBusStaticMembershipOptions staticOpts =
            _options.CurrentValue.Cluster.Bus.Static;

        List<ClusterPeer> peers = [];
        foreach (HttpBusStaticPeerOptions? entry in staticOpts.Instances)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Url)
                || !Uri.TryCreate(entry.Url.Trim(), UriKind.Absolute, out Uri? uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                _logger?.LogWarning("Ignoring invalid static cluster member. Check the configured ID and absolute HTTP URL.");
                continue;
            }

            peers.Add(new ClusterPeer(entry.Id.Trim(), uri));
        }

        return Task.FromResult<IReadOnlyList<ClusterPeer>>(peers);
    }
}
