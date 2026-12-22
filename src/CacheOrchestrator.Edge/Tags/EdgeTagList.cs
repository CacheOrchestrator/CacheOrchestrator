using System.Collections;

namespace CacheOrchestrator.Edge.Tags;

/// <summary>Projected tags of one response together with their header value.</summary>
internal sealed class EdgeTagList : IReadOnlyList<string>
{
    private readonly string[] _tags;
    private Tuple<char, string>? _joined;

    public EdgeTagList(string[] tags)
    {
        _tags = tags;
        // Projected tags are ASCII. One separator stands between adjacent tags.
        HeaderBytes = tags.Sum(static tag => tag.Length) + Math.Max(0, tags.Length - 1);
    }

    public int HeaderBytes { get; }

    public int Count => _tags.Length;

    public string this[int index] => _tags[index];

    /// <summary>Joins the tags. Every response with the same tags reuses the string.</summary>
    public static string Join(IReadOnlyList<string> tags, char separator) =>
        tags is EdgeTagList list ? list.Join(separator) : string.Join(separator, tags);

    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)_tags).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _tags.GetEnumerator();

    private string Join(char separator)
    {
        Tuple<char, string>? joined = Volatile.Read(ref _joined);
        if (joined?.Item1 != separator)
            Volatile.Write(ref _joined, joined = new(separator, string.Join(separator, _tags)));
        return joined.Item2;
    }
}
