using CacheOrchestrator.Configuration;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using CacheOrchestrator.Entity;
using System.Text;

namespace CacheOrchestrator.EFCore;

/// <summary>Formats an EF primary key as a CacheOrchestrator resource id.</summary>
internal static class EntityResourceIdFormatter
{
    /// <summary>
    /// Stringifies PK parts with invariant culture, joins composite keys with <c>:</c>,
    /// then <see cref="DomainName.NormalizeResourceId"/>.
    /// </summary>
    public static string? TryFormat(EntityEntry entry) => TryFormat(entry, toProvider: false);

    /// <summary>
    /// The same id built from the values the database stores. Returns <see langword="null"/> when no key
    /// part has a value converter or the result equals <see cref="TryFormat(EntityEntry)"/>.
    /// A converted key (<c>ProductId(5)</c>, an enum) is cached as <c>5</c> by a route value and as the
    /// model text by a typed id, so callers invalidate both.
    /// </summary>
    public static string? TryFormatProvider(EntityEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        IKey? key = entry.Metadata.FindPrimaryKey();
        if (key is null || !key.Properties.Any(static property => Converter(property) is not null))
            return null;

        string? id = TryFormat(entry, toProvider: true);
        return string.Equals(id, TryFormat(entry, toProvider: false), StringComparison.Ordinal) ? null : id;
    }

    private static string? TryFormat(EntityEntry entry, bool toProvider)
    {
        ArgumentNullException.ThrowIfNull(entry);

        IKey? key = entry.Metadata.FindPrimaryKey();
        if (key is null || key.Properties.Count == 0)
            return null;

        if (key.Properties.Count == 1)
            return NormalizePart(Value(entry, key.Properties[0], toProvider));

        StringBuilder raw = new();
        for (int i = 0; i < key.Properties.Count; i++)
        {
            string? part = FormatPart(Value(entry, key.Properties[i], toProvider));
            if (part is null)
                return null;

            if (i > 0)
                raw.Append(':');
            raw.Append(Uri.EscapeDataString(part));
        }

        string normalized = DomainName.NormalizeResourceId(raw.ToString());
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    private static ValueConverter? Converter(IProperty property) =>
        property.GetValueConverter() ?? property.FindTypeMapping()?.Converter;

    private static object? Value(EntityEntry entry, IProperty property, bool toProvider)
    {
        object? value = entry.Property(property).CurrentValue;
        return toProvider && value is not null && Converter(property) is { } converter
            ? converter.ConvertToProvider(value)
            : value;
    }

    private static string? NormalizePart(object? value)
    {
        string? formatted = FormatPart(value);
        if (formatted is null)
            return null;

        string normalized = DomainName.NormalizeResourceId(formatted);
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    private static string? FormatPart(object? value)
    {
        if (value is null)
            return null;

        string text = ResourceId.Format(value);
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
