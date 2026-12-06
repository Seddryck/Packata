using Packata.Core;
using Packata.Core.Contracts;

namespace Packata.ResourceReaders;

/// <summary>Converts a raw inline cell after the reader applies the effective missing markers.</summary>
public sealed record InlineFieldBinding(Func<object, object> Convert)
{
    /// <summary>The binding key for Packata's inline reader.</summary>
    public const string ReaderKey = "packata.inline";

    internal static bool IsGeoPoint(DataField field)
        => string.Equals(field.LogicalType?.Trim(), "geopoint", StringComparison.OrdinalIgnoreCase);

    internal static InlineFieldBinding GeoPoint(DataField field, Func<GeoPoint, object> project)
    {
        var format = GeoPointParser.DeclaredFormat(field.Format)
            ?? throw new NotSupportedException($"Inline geopoint field '{field.Name}' has unsupported format '{field.Format}'.");
        return new(value => GeoPointParser.Decode(value, format) is { } point
            ? project(point)
            : throw new FormatException($"Inline geopoint field '{field.Name}' does not contain a valid {format.ToString().ToLowerInvariant()} geopoint."));
    }
}
