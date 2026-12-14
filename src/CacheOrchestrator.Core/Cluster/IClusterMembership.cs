namespace CacheOrchestrator.Cluster;

/// <summary>
/// Resolves peer instances for the cluster command bus. Discovery only — isolation uses
/// <c>Cache:Namespace</c> on each command.
/// </summary>
public interface IClusterMembership
{
    /// <summary>Optional short label for diagnostics (e.g. <c>Null</c>, <c>Static</c>).</summary>
    string Kind { get; }

    /// <summary>
    /// Returns known peers, which may include the local instance. Discovery labels
    /// can be synthetic. Receivers ignore commands from their own instance ID.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<IReadOnlyList<ClusterPeer>> GetPeersAsync(CancellationToken cancellationToken = default);
}
