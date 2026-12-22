namespace CacheOrchestrator.Invalidation;

/// <summary>
/// Remembers recent evictions of one process. A value whose preparation started before the eviction of one
/// of its tags may contain old data and must not stay in a cache.
/// </summary>
/// <remarks>
/// Order comes from a counter, so clock differences and resolution do not matter. When old marks are dropped,
/// work that started before the oldest remaining mark counts as invalidated.
/// </remarks>
internal sealed class InvalidationJournal(int capacity = 10_000)
{
#if NET9_0_OR_GREATER
    private readonly Lock _sync = new();
#else
    private readonly object _sync = new();
#endif
    private readonly Dictionary<string, long> _marks = new(StringComparer.Ordinal);
    private readonly Queue<(string Tag, long Mark)> _order = new();
    private long _current;
    private long _dropped;

    /// <summary>Position to capture before reading the source.</summary>
    public long Position => Volatile.Read(ref _current);

    /// <summary>Records an eviction. Call it before the stores are cleared.</summary>
    public void Mark(string tag)
    {
        lock (_sync)
        {
            long mark = _current + 1;
            _marks[tag] = mark;
            _order.Enqueue((tag, mark));
            if (_order.Count > capacity)
            {
                (string oldTag, long oldMark) = _order.Dequeue();
                _dropped = oldMark;
                if (_marks[oldTag] == oldMark)
                    _marks.Remove(oldTag);
            }

            Volatile.Write(ref _current, mark);
        }
    }

    /// <summary>Whether any of the tags was evicted after <paramref name="position"/>.</summary>
    public bool IsInvalidatedSince(long position, IEnumerable<string> tags)
    {
        if (Position == position)
            return false;

        lock (_sync)
        {
            if (position < _dropped)
                return true;

            foreach (string tag in tags)
            {
                if (IsMarkedSince(position, tag))
                    return true;
            }

            return false;
        }
    }

    /// <summary>Tags evicted after <paramref name="position"/>; all of them when the marks are no longer known.</summary>
    public string[] InvalidatedSince(long position, IEnumerable<string> tags)
    {
        if (Position == position)
            return [];

        lock (_sync)
        {
            return position < _dropped
                ? [.. tags]
                : [.. tags.Where(tag => IsMarkedSince(position, tag))];
        }
    }

    private bool IsMarkedSince(long position, string tag) =>
        _marks.TryGetValue(tag, out long mark) && mark > position;
}
