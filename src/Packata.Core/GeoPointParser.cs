using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Packata.Core;

/// <summary>Parses Data Package geopoint values into longitude and latitude coordinates.</summary>
public static class GeoPointParser
{
    /// <summary>Parses a point using the specified input format.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The format is undefined.</exception>
    /// <exception cref="JsonException">The selected JSON format contains malformed JSON.</exception>
    /// <exception cref="FormatException">The text does not represent a point in the selected format.</exception>
    public static GeoPoint Parse(ReadOnlySpan<char> text, GeoPointFormat format = GeoPointFormat.Default)
    {
        if (format == GeoPointFormat.Auto)
        {
            text = text.TrimStart();
            format = text.IsEmpty ? GeoPointFormat.Default : text[0] switch
            {
                '[' => GeoPointFormat.Array,
                '{' => GeoPointFormat.Object,
                _ => GeoPointFormat.Default
            };
        }

        return format switch
        {
            GeoPointFormat.Default => ParseDefault(text),
            GeoPointFormat.Array => ParseArray(text),
            GeoPointFormat.Object => ParseObject(text),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown geopoint format.")
        };
    }

    /// <summary>Tries to parse a comma-separated longitude and latitude.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out GeoPoint point)
        => TryParse(text, GeoPointFormat.Default, out point);

    /// <summary>Tries to parse a point using the specified input format.</summary>
    /// <returns>True when the value is a valid point. False for malformed values or undefined formats.</returns>
    public static bool TryParse(ReadOnlySpan<char> text, GeoPointFormat format, out GeoPoint point)
    {
        point = default;
        if (!Enum.IsDefined(format)) return false;

        try
        {
            point = Parse(text, format);
            return true;
        }
        catch (Exception error) when (error is FormatException or JsonException or EncoderFallbackException
            or ArgumentException { InnerException: EncoderFallbackException })
        {
            return false;
        }
    }

    /// <summary>Parses a comma-separated longitude and latitude using invariant numeric formatting.</summary>
    /// <exception cref="FormatException">The text does not contain two finite coordinates.</exception>
    public static GeoPoint ParseDefault(ReadOnlySpan<char> text)
    {
        var separator = text.IndexOf(',');
        if (separator >= 0
            && double.TryParse(text[..separator].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude)
            && double.TryParse(text[(separator + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
            && double.IsFinite(longitude) && double.IsFinite(latitude))
            return new GeoPoint(longitude, latitude);

        throw new FormatException("Expected a geopoint in longitude, latitude format.");
    }

    /// <summary>Parses a JSON array containing longitude and latitude in that order.</summary>
    /// <exception cref="JsonException">The text is malformed JSON.</exception>
    /// <exception cref="FormatException">The array does not contain exactly two finite numbers.</exception>
    public static GeoPoint ParseArray(ReadOnlySpan<char> text)
    {
        var array = JsonSerializer.Deserialize<JsonElement>(text);
        if (array.ValueKind == JsonValueKind.Array && array.GetArrayLength() == 2
            && TryReadCoordinate(array[0], out var longitude)
            && TryReadCoordinate(array[1], out var latitude))
            return new GeoPoint(longitude, latitude);

        throw new FormatException("Expected a geopoint array containing two numbers in longitude, latitude order.");
    }

    /// <summary>Parses a JSON object containing exactly the numeric <c>lon</c> and <c>lat</c> properties.</summary>
    /// <exception cref="JsonException">The text is malformed JSON.</exception>
    /// <exception cref="FormatException">The object does not contain the two expected finite coordinates.</exception>
    public static GeoPoint ParseObject(ReadOnlySpan<char> text)
    {
        var obj = JsonSerializer.Deserialize<JsonElement>(text);
        if (obj.ValueKind == JsonValueKind.Object && obj.EnumerateObject().Count() == 2
            && obj.TryGetProperty("lon", out var lon) && TryReadCoordinate(lon, out var longitude)
            && obj.TryGetProperty("lat", out var lat) && TryReadCoordinate(lat, out var latitude))
            return new GeoPoint(longitude, latitude);

        throw new FormatException("Expected a geopoint object with numeric lon and lat properties.");
    }

    internal static GeoPointFormat? DeclaredFormat(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        null or "" or "default" => GeoPointFormat.Default,
        "array" => GeoPointFormat.Array,
        "object" => GeoPointFormat.Object,
        _ => null
    };

    internal static GeoPoint? Decode(object value, GeoPointFormat format)
    {
        if (value is string text) return TryParse(text.AsSpan(), format, out var parsed) ? parsed : null;
        return (format, value) switch
        {
            (_, GeoPoint point) when double.IsFinite(point.Longitude) && double.IsFinite(point.Latitude) => point,
            (GeoPointFormat.Array, IList { Count: 2 } array) => DecodeCoordinates(array[0], array[1]),
            (GeoPointFormat.Object, IReadOnlyDictionary<string, object?> { Count: 2 } map)
                when map.TryGetValue("lon", out var lon) && map.TryGetValue("lat", out var lat)
                => DecodeCoordinates(lon, lat),
            _ => null
        };
    }

    private static GeoPoint? DecodeCoordinates(object? longitude, object? latitude)
    {
        var lon = Coordinate(longitude);
        var lat = Coordinate(latitude);
        return double.IsFinite(lon) && double.IsFinite(lat) ? new(lon, lat) : null;
    }

    private static double Coordinate(object? value) => value switch
    {
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        BigInteger number => (double)number,
        _ => double.NaN
    };

    private static bool TryReadCoordinate(JsonElement value, out double coordinate)
    {
        coordinate = default;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out coordinate) && double.IsFinite(coordinate);
    }
}
