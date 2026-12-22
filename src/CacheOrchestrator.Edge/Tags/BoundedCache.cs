using System.Collections.Concurrent;

namespace CacheOrchestrator.Edge.Tags;

/// <summary>
/// Keeps recently added values in two generations. A full generation replaces the older one, which bounds memory
/// without tracking the use of each entry. Losing a value only means that it is computed again.
/// </summary>
internal sealed class BoundedCache<TKey, TValue>(int generationSize, IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
    where TValue : class
{
    private Generation _current = new(comparer);
    private Generation _previous = new(comparer);

    public int Count => Volatile.Read(ref _current).Values.Count + Volatile.Read(ref _previous).Values.Count;

    public bool TryGet(TKey key, out TValue? value)
    {
        if (Volatile.Read(ref _current).Values.TryGetValue(key, out value))
            return true;
        if (!Volatile.Read(ref _previous).Values.TryGetValue(key, out value))
            return false;
        Add(key, value);
        return true;
    }

    public void Add(TKey key, TValue value)
    {
        Generation current = Volatile.Read(ref _current);
        if (!current.Values.TryAdd(key, value) || Interlocked.Increment(ref current.Added) != generationSize)
            return;

        // Exactly one thread fills a generation and gets here.
        Volatile.Write(ref _previous, current);
        Volatile.Write(ref _current, new Generation(comparer));
    }

    private sealed class Generation(IEqualityComparer<TKey>? comparer)
    {
        public readonly ConcurrentDictionary<TKey, TValue> Values = new(comparer);
        public int Added;
    }
}
