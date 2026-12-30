using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Runtime.CompilerServices;

namespace CacheOrchestrator.EFCore;

/// <summary>
/// Snapshots mapped <c>Added</c>/<c>Modified</c>/<c>Deleted</c> entries in <c>SavingChanges</c>
/// and materializes ids after a successful save. Invalidation waits for the owning transaction's commit.
/// </summary>
/// <remarks>
/// Register as a singleton and attach per <c>DbContext</c> with
/// <c>DbContextOptionsBuilder.AddCacheOrchestratorInvalidation</c>.
/// Pending work is stored per context (not on this instance) so pooling is safe.
/// </remarks>
internal sealed class CacheInvalidationSaveChangesInterceptor : SaveChangesInterceptor
{
    private static readonly ConditionalWeakTable<DbContext, List<PendingChange>> Pending = [];

    private readonly CacheInvalidationTransactionInterceptor _transactions;
    private readonly IEntityCacheMappingResolver _resolver;
    private readonly IOptionsMonitor<EfCoreInvalidationOptions> _options;
    private readonly ILogger<CacheInvalidationSaveChangesInterceptor> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CacheInvalidationSaveChangesInterceptor"/> class.
    /// </summary>
    internal CacheInvalidationSaveChangesInterceptor(
        CacheInvalidationTransactionInterceptor transactions,
        IEntityCacheMappingResolver resolver,
        IOptionsMonitor<EfCoreInvalidationOptions> options,
        ILogger<CacheInvalidationSaveChangesInterceptor> logger)
    {
        ArgumentNullException.ThrowIfNull(transactions);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _transactions = transactions;
        _resolver = resolver;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Capture(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Capture(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        ProcessSavedChangesAsync(eventData.Context).AsTask().GetAwaiter().GetResult();
        return base.SavedChanges(eventData, result);
    }

    /// <inheritdoc />
    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        // Capture successful writes despite caller cancellation. The owning transaction controls
        // when these ids become eligible for invalidation.
        await ProcessSavedChangesAsync(eventData.Context).ConfigureAwait(false);
        return await base.SavedChangesAsync(eventData, result, CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        Discard(eventData.Context);
        base.SaveChangesFailed(eventData);
    }

    /// <inheritdoc />
    public override Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    /// <inheritdoc />
    public override void SaveChangesCanceled(DbContextEventData eventData) => Discard(eventData.Context);

    /// <inheritdoc />
    public override Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return Task.CompletedTask;
    }

    private void Capture(DbContext? context)
    {
        if (context is null)
            return;

        Discard(context);

        if (!_options.CurrentValue.Enabled)
            return;

        List<PendingChange>? pending = null;
        IEnumerable<EntityEntry> entries = context.ChangeTracker.Entries();
        Dictionary<IKey, Dictionary<object?[], EntityEntry>>? owners = null;
        HashSet<object>? captured = null;
        foreach (EntityEntry changed in entries)
        {
            if (changed.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
                continue;

            // Owned values belong to the aggregate. Its state can remain Unchanged.
            // Resolve through tracked keys only, including shadow FKs and nested ownership.
            EntityEntry? entry = changed;
            while (entry?.Metadata.FindOwnership() is { } ownership)
            {
                owners ??= [];
                IKey key = ownership.PrincipalKey;
                if (!owners.TryGetValue(key, out Dictionary<object?[], EntityEntry>? index))
                {
                    index = new(new OwnerKeyComparer(key));
                    foreach (EntityEntry candidate in entries)
                    {
                        if (ownership.PrincipalEntityType.IsAssignableFrom(candidate.Metadata))
                            index[Values(candidate, key.Properties)] = candidate;
                    }
                    owners.Add(key, index);
                }
                index.TryGetValue(Values(entry, ownership.Properties), out entry);
            }
            if (entry is null || entry.Metadata.FindPrimaryKey() is null)
                continue;
            if (entry != changed && (entry.State != EntityState.Unchanged
                || !(captured ??= new(ReferenceEqualityComparer.Instance)).Add(entry.Entity)))
            {
                continue;
            }

            if (!_resolver.TryResolve(entry.Metadata, out EntityCacheMapping mapping))
                continue;

            bool deleted = entry.State == EntityState.Deleted;
            pending ??= [];
            pending.Add(new PendingChange(entry, mapping, entry.State,
                deleted ? EntityResourceIdFormatter.TryFormat(entry) : null,
                deleted ? EntityResourceIdFormatter.TryFormatProvider(entry) : null));
        }

        if (pending is { Count: > 0 })
            Pending.Add(context, pending);
    }

    private static object?[] Values(EntityEntry entry, IReadOnlyList<IProperty> properties) =>
        properties.Select(property => entry.Property(property).CurrentValue).ToArray();

    private sealed class OwnerKeyComparer(IKey key) : IEqualityComparer<object?[]>
    {
        private readonly ValueComparer[] _comparers = key.Properties.Select(p => p.GetKeyValueComparer()).ToArray();

        public bool Equals(object?[]? x, object?[]? y)
        {
            if (x is null || y is null)
                return x == y;
            for (int i = 0; i < _comparers.Length; i++)
            {
                if (!_comparers[i].Equals(x[i], y[i]))
                    return false;
            }
            return true;
        }

        public int GetHashCode(object?[] values)
        {
            HashCode hash = new();
            for (int i = 0; i < _comparers.Length; i++)
                hash.Add(values[i] is { } value ? _comparers[i].GetHashCode(value) : 0);
            return hash.ToHashCode();
        }
    }

    private async ValueTask ProcessSavedChangesAsync(DbContext? context)
    {
        if (context is null)
            return;

        if (!Pending.TryGetValue(context, out List<PendingChange>? pending))
            return;

        Discard(context);

        if (pending.Count == 0 || !_options.CurrentValue.Enabled)
            return;

        EfCoreInvalidationOptions opts = _options.CurrentValue;
        Dictionary<(string Domain, string EntityKind), PendingInvalidationGroup> groups = [];
        foreach (PendingChange change in pending)
        {
            (string Domain, string EntityKind) key = (change.Mapping.Domain, change.Mapping.EntityKind);
            groups.TryGetValue(key, out PendingInvalidationGroup? group);
            if (group?.BulkThresholdReached == true)
                continue;

            string? id = change.State == EntityState.Deleted
                ? change.ResourceIdAtCapture
                : EntityResourceIdFormatter.TryFormat(change.Entry);

            if (string.IsNullOrEmpty(id))
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(
                        "Skipping cache invalidation for {ClrType}: primary key could not be formatted.",
                        change.Entry.Metadata.ClrType.Name);
                }

                continue;
            }

            if (group is null)
            {
                group = new PendingInvalidationGroup();
                groups[key] = group;
            }

            string? providerId = change.State == EntityState.Deleted
                ? change.ProviderIdAtCapture
                : EntityResourceIdFormatter.TryFormatProvider(change.Entry);
            bool added = group.Add(id);
            if (providerId is not null)
                added |= group.Add(providerId);

            if (added
                && opts.OnBulk != EfCoreOnBulk.Entities
                && opts.BulkThreshold > 0
                && group.Ids.Count >= opts.BulkThreshold)
            {
                group.BulkThresholdReached = true;
            }
        }

        EfInvalidationWork[] work = groups.Select(group => new EfInvalidationWork(
            group.Key.Domain, group.Key.EntityKind, group.Value.Ids, opts.OnBulk, opts.BulkThreshold,
            opts.InvalidateEntitySets)).ToArray();
        await _transactions.PublishAsync(context, work).ConfigureAwait(false);
    }

    private static void Discard(DbContext? context)
    {
        if (context is null)
            return;

        Pending.Remove(context);
    }

    private sealed class PendingChange(
        EntityEntry entry,
        EntityCacheMapping mapping,
        EntityState state,
        string? resourceIdAtCapture,
        string? providerIdAtCapture)
    {
        public EntityEntry Entry { get; } = entry;
        public EntityCacheMapping Mapping { get; } = mapping;
        public EntityState State { get; } = state;
        public string? ResourceIdAtCapture { get; } = resourceIdAtCapture;
        public string? ProviderIdAtCapture { get; } = providerIdAtCapture;
    }

    private sealed class PendingInvalidationGroup
    {
        private const int HashSetThreshold = 4;
        private HashSet<string>? _seen;

        public List<string> Ids { get; } = [];
        public bool BulkThresholdReached { get; set; }

        public bool Add(string id)
        {
            if (_seen is not null)
            {
                if (!_seen.Add(id))
                    return false;
            }
            else
            {
                if (Ids.Contains(id, StringComparer.Ordinal))
                    return false;

                if (Ids.Count == HashSetThreshold)
                {
                    _seen = new HashSet<string>(Ids, StringComparer.Ordinal) { id };
                }
            }

            Ids.Add(id);
            return true;
        }
    }
}
