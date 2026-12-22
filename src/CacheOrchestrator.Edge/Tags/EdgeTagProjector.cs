using System.Security.Cryptography;
using System.Text;

namespace CacheOrchestrator.Edge.Tags;

/// <summary>Projects canonical CacheOrchestrator tags into fixed-length opaque edge tags.</summary>
public sealed class EdgeTagProjector
{
    // Every response repeats its tags, so recent results are kept. Together the limits hold a few megabytes.
    internal const int TagGenerationSize = 4096;
    internal const int ListGenerationSize = 512;
    private const int MaxCachedTagLength = 256;
    private const int MaxCachedListCount = 32;
    private readonly BoundedCache<(string Namespace, string Tag), string> _tags = new(TagGenerationSize);
    private readonly BoundedCache<ListKey, EdgeTagList> _lists = new(ListGenerationSize);

    /// <summary>Projects one canonical tag using a stable versioned format.</summary>
    public string Project(string edgeNamespace, string canonicalTag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(edgeNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalTag);

        if (canonicalTag.Length > MaxCachedTagLength)
            return Compute(edgeNamespace, canonicalTag);
        if (_tags.TryGet((edgeNamespace, canonicalTag), out string? projected))
            return projected!;

        projected = Compute(edgeNamespace, canonicalTag);
        _tags.Add((edgeNamespace, canonicalTag), projected);
        return projected;
    }

    internal int CachedTagCount => _tags.Count;

    internal int CachedListCount => _lists.Count;

    /// <summary>Projects all tags of one response in their original order.</summary>
    internal EdgeTagList ProjectAll(string edgeNamespace, IReadOnlyList<string> canonicalTags)
    {
        var lookup = new ListKey(edgeNamespace, canonicalTags);
        bool cacheable = canonicalTags.Count <= MaxCachedListCount;
        if (cacheable && _lists.TryGet(lookup, out EdgeTagList? projected))
            return projected!;

        string[] canonical = [.. canonicalTags];
        projected = new EdgeTagList(Array.ConvertAll(canonical, tag => Project(edgeNamespace, tag)));
        // The key needs its own copy, because the caller may change its list later.
        if (cacheable && Array.TrueForAll(canonical, static tag => tag.Length <= MaxCachedTagLength))
            _lists.Add(new ListKey(edgeNamespace, canonical), projected);
        return projected;
    }

    private static string Compute(string edgeNamespace, string canonicalTag) =>
        $"coe1-{Hash(edgeNamespace, 8)}-{Hash(canonicalTag, 32)}";

    private static string Hash(string value, int bytes)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash.AsSpan(0, bytes)).ToLowerInvariant();
    }

    private readonly struct ListKey(string edgeNamespace, IReadOnlyList<string> tags) : IEquatable<ListKey>
    {
        private readonly string _namespace = edgeNamespace;
        private readonly IReadOnlyList<string> _tags = tags;

        public bool Equals(ListKey other)
        {
            if (_namespace != other._namespace || _tags.Count != other._tags.Count)
                return false;
            for (int i = 0; i < _tags.Count; i++)
            {
                if (_tags[i] != other._tags[i])
                    return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is ListKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(_namespace);
            for (int i = 0; i < _tags.Count; i++)
                hash.Add(_tags[i]);
            return hash.ToHashCode();
        }
    }
}
