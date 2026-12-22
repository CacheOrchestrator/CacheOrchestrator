using CacheOrchestrator.Invalidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Logging;

namespace CacheOrchestrator.OutputCache;

/// <summary>
/// Keeps a response out of Output Cache when one of its tags was evicted while the response was prepared.
/// </summary>
internal sealed class OutputCacheLateResponseGuard(IOutputCacheStore store, ILogger<OutputCacheLateResponseGuard> logger)
{
    private readonly InvalidationJournal _journal = new();

    /// <summary>Records an eviction. Call it before the store is cleared.</summary>
    public void Mark(string tag) => _journal.Mark(tag);

    /// <summary>Starts to follow a request.</summary>
    public Fill Begin() => new(this, _journal.Position);

    internal sealed class Fill(OutputCacheLateResponseGuard guard, long position)
    {
        private IReadOnlyCollection<string> _tags = [];

        /// <summary>
        /// Returns false when the response must not be stored. Otherwise checks again after the middleware
        /// has stored it, because an eviction can still come between this decision and the write.
        /// </summary>
        public bool TryAccept(HttpContext http, HashSet<string> tags)
        {
            if (guard._journal.IsInvalidatedSince(position, tags))
                return false;

            _tags = tags;
            http.Response.OnCompleted(static state => ((Fill)state).RecheckAsync(), this);
            return true;
        }

        private async Task RecheckAsync()
        {
            // The store has no removal by key. The direct call does not mark the tags again,
            // so responses that started after the eviction are not affected.
            foreach (string tag in guard._journal.InvalidatedSince(position, _tags))
            {
                try
                {
                    await guard.Store.EvictByTagAsync(tag, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    guard.Logger.LogWarning(
                        "Failed to remove a response stored during an invalidation of tag '{Tag}' ({ErrorType}).",
                        tag, ex.GetType().Name);
                }
            }
        }
    }

    private IOutputCacheStore Store { get; } = store;

    private ILogger<OutputCacheLateResponseGuard> Logger { get; } = logger;
}
