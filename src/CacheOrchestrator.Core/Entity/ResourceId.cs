using System.Collections;
using System.Globalization;

namespace CacheOrchestrator.Entity;

internal static class ResourceId
{
    // Match database key equality. DateTime compares wall-clock ticks regardless of Kind.
    public static string Format<TId>(TId id) where TId : notnull => id switch
    {
        string text => text,
        byte[] bytes => Convert.ToHexString(bytes).ToLowerInvariant(),
        DateTime time => time.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        DateTimeOffset instant => instant.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("O", CultureInfo.InvariantCulture),
        IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
        _ => id.ToString() ?? string.Empty
    };

    // Existing binaries can bind a collection to DependsOn<TId>(string, TId).
    public static IEnumerable<EntityRef> Dependencies(string kind, object id)
    {
        if (id is IEnumerable values and not string and not byte[])
        {
            foreach (object? value in values)
            {
                if (value is not null)
                    yield return new EntityRef(kind, Format(value));
            }
        }
        else
        {
            yield return new EntityRef(kind, Format(id));
        }
    }
}
