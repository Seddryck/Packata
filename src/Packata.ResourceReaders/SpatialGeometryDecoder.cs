using System.Buffers.Binary;
using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.IO.Converters;
using Packata.Core.Contracts;
using Packata.Core.Execution;

namespace Packata.ResourceReaders;

/// <summary>Decodes spatial values independently of the CLR representation selected for a reader.</summary>
internal static class SpatialGeometryDecoder
{
    private const double WebMercatorRadius = 6378137;

    private static readonly JsonSerializerOptions GeoJsonOptions = new()
    {
        Converters = { new GeoJsonConverterFactory(new GeometryFactory()) }
    };

    internal static bool Supports(SpatialEncoding? encoding)
        => encoding is SpatialEncoding.Wkt or SpatialEncoding.Ewkt or SpatialEncoding.Wkb
            or SpatialEncoding.Ewkb or SpatialEncoding.GeoJson;
    internal static SpatialValueInspection Inspect(object value, SpatialDescriptor spatial) => InspectValue(value, spatial, null);

    internal static SpatialValueInspection InspectExtent(object value, SpatialDescriptor spatial, SpatialExtent extent)
        => InspectValue(value, spatial, extent);

    private static SpatialValueInspection InspectValue(object value, SpatialDescriptor spatial, SpatialExtent? extent)
    {
        try
        {
            return InspectGeometry(Decode(value, spatial), spatial, extent);
        }
        catch (NotSupportedException)
        {
            return new(null, DiagnosticCode: "SPATIAL_ENCODING_OR_REPRESENTATION_UNSUPPORTED");
        }
        catch (FormatException)
        {
            return default;
        }
    }

    internal static Geometry Decode(object value, SpatialDescriptor spatial)
    {
        if (value is Geometry geometry) return geometry;
        return (spatial.Encoding, value) switch
        {
            (SpatialEncoding.Wkt or SpatialEncoding.Ewkt, string text) => ReadWkt(text),
            (SpatialEncoding.Wkb or SpatialEncoding.Ewkb, byte[] bytes) => ReadWkb(bytes),
            (SpatialEncoding.Wkb or SpatialEncoding.Ewkb, ReadOnlyMemory<byte> bytes) => ReadWkb(bytes.ToArray()),
            (SpatialEncoding.Wkb or SpatialEncoding.Ewkb, string text) => ReadWkb(ReadWkbText(text, spatial)),
            (SpatialEncoding.GeoJson, JsonElement json) => ReadGeoJson(json, spatial),
            (SpatialEncoding.GeoJson, string json) => ReadGeoJson(json, spatial),
            _ => throw new NotSupportedException("No decoder is available for this combination of source value and spatial encoding.")
        };
    }

    private static byte[] ReadWkbText(string text, SpatialDescriptor spatial)
    {
        var decode = WkbTextTransport.FindDecoder(spatial.TextTransport ?? "hex")
            ?? throw new NotSupportedException("Unsupported WKB text transport.");
        return decode(text);
    }

    private static Geometry ReadWkt(string text)
    {
        try
        {
            text = text.Trim();
            CheckWktDepth(text);
            using var reader = new StringReader(text);
            var decoded = new WKTReader { IsOldNtsCoordinateSyntaxAllowed = false }.Read(reader);
            if (decoded is null || !string.IsNullOrWhiteSpace(reader.ReadToEnd()))
                throw new FormatException("Expected one WKT geometry.");
            return decoded;
        }
        catch (Exception exception) when (exception is ParseException or ArgumentException or OverflowException)
        {
            throw new FormatException("Invalid WKT geometry.", exception);
        }
    }

    private static Geometry ReadWkb(byte[] bytes)
    {
        var remaining = bytes.AsSpan();
        CheckWkb(ref remaining, 0);
        if (!remaining.IsEmpty) throw new FormatException("Expected one WKB geometry.");
        try
        {
            return new WKBReader { IsStrict = true }.Read(bytes);
        }
        catch (ParseException exception)
        {
            throw new FormatException("Invalid WKB geometry.", exception);
        }
    }

    // Check framing and bound collection nesting before handing binary input to the geometry reader.
    private static void CheckWkb(ref Span<byte> remaining, int depth)
    {
        if (depth >= 64) throw new NotSupportedException("WKB nesting exceeds the supported depth.");
        var (littleEndian, type, positionSize) = ReadWkbHeader(ref remaining);
        switch (type)
        {
            case 1:
                SkipWkb(ref remaining, positionSize);
                break;
            case 2:
                SkipWkbPositions(ref remaining, littleEndian, positionSize);
                break;
            case 3:
                var rings = ReadWkbInteger(ref remaining, littleEndian);
                for (var index = 0u; index < rings; index++)
                    SkipWkbPositions(ref remaining, littleEndian, positionSize);
                break;
            case 4 or 5 or 6 or 7:
                var members = ReadWkbInteger(ref remaining, littleEndian);
                for (var index = 0u; index < members; index++)
                    CheckWkb(ref remaining, depth + 1);
                break;
            default:
                throw new FormatException("Invalid WKB geometry type.");
        }
    }

    private static (bool LittleEndian, uint Type, int PositionSize) ReadWkbHeader(ref Span<byte> remaining)
    {
        if (remaining.IsEmpty || remaining[0] > 1) throw new FormatException("Invalid WKB byte order.");
        var littleEndian = remaining[0] == 1;
        remaining = remaining[1..];
        var header = ReadWkbInteger(ref remaining, littleEndian);
        var typeCode = header & 0x0FFFFFFF;
        var dimensionCode = typeCode / 1000;
        var type = typeCode % 1000;
        if (dimensionCode > 3 || (header & 0x10000000) != 0)
            throw new NotSupportedException("Unsupported WKB coordinate layout.");
        var hasZ = dimensionCode is 1 or 3 || (header & 0x80000000) != 0;
        var hasM = dimensionCode is 2 or 3 || (header & 0x40000000) != 0;
        var positionSize = sizeof(double) * (2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0));
        if ((header & 0x20000000) != 0) SkipWkb(ref remaining, sizeof(uint));
        return (littleEndian, type, positionSize);
    }

    private static void SkipWkbPositions(ref Span<byte> remaining, bool littleEndian, int positionSize)
    {
        var count = ReadWkbInteger(ref remaining, littleEndian);
        SkipWkb(ref remaining, (long)count * positionSize);
    }

    private static uint ReadWkbInteger(ref Span<byte> remaining, bool littleEndian)
    {
        if (remaining.Length < sizeof(uint)) throw new FormatException("Truncated WKB geometry.");
        var value = littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(remaining) : BinaryPrimitives.ReadUInt32BigEndian(remaining);
        remaining = remaining[sizeof(uint)..];
        return value;
    }

    private static void SkipWkb(ref Span<byte> remaining, long size)
    {
        if (size > remaining.Length) throw new FormatException("Truncated WKB geometry.");
        remaining = remaining[(int)size..];
    }

    private static Geometry ReadGeoJson(string json, SpatialDescriptor spatial)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ReadGeoJson(document.RootElement, spatial);
        }
        catch (JsonException exception)
        {
            throw new FormatException("Invalid GeoJSON geometry.", exception);
        }
    }

    private static Geometry ReadGeoJson(JsonElement json, SpatialDescriptor spatial)
    {
        if (spatial.AxisLayout is SpatialAxisLayout.XYM or SpatialAxisLayout.XYZM)
            throw new NotSupportedException("GeoJSON does not support a declared measure ordinate.");

        try
        {
            CheckGeoJsonGeometry(json);
            return json.Deserialize<Geometry>(GeoJsonOptions) ?? throw new FormatException("Expected a GeoJSON geometry.");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new FormatException("Invalid GeoJSON geometry.", exception);
        }
    }

    private static void CheckGeoJsonGeometry(JsonElement geometry)
    {
        if (geometry.ValueKind != JsonValueKind.Object || !geometry.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String)
            throw new FormatException("Expected a GeoJSON geometry.");
        if (type.GetString() == "GeometryCollection")
        {
            if (!geometry.TryGetProperty("geometries", out var members))
                throw new FormatException("Expected a GeoJSON geometries array.");
            foreach (var member in members.EnumerateArray()) CheckGeoJsonGeometry(member);
            return;
        }

        if (type.GetString() is not ("Point" or "LineString" or "Polygon" or "MultiPoint" or "MultiLineString" or "MultiPolygon")
            || !geometry.TryGetProperty("coordinates", out var positions))
            throw new FormatException("Expected GeoJSON geometry coordinates.");
        CheckGeoJsonPositions(positions);
    }

    private static void CheckGeoJsonPositions(JsonElement array)
    {
        if (array.GetArrayLength() == 0) return;
        if (array[0].ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray()) CheckGeoJsonPositions(item);
            return;
        }

        if (array.GetArrayLength() > 3) throw new NotSupportedException("GeoJSON positions with more than three ordinates are unsupported.");
        if (array.GetArrayLength() < 2 || array.EnumerateArray().Any(item => !double.IsFinite(item.GetDouble())))
            throw new FormatException("A GeoJSON position must contain two or three finite numbers.");
    }

    private static void CheckWktDepth(string text)
    {
        var depth = 0;
        foreach (var character in text)
        {
            if (character == '(' && ++depth > 64)
                throw new NotSupportedException("WKT nesting exceeds the supported depth.");
            if (character == ')') depth--;
        }
    }

    internal static SpatialValueInspection InspectGeometry(Geometry geometry, SpatialDescriptor spatial, SpatialExtent? extent = null)
    {
        if (!Enum.TryParse<SpatialSubtype>(geometry.GeometryType, out var subtype))
            return default;
        var inspection = new SpatialValueInspection(subtype, spatial.AxisLayout is { } layout ? MatchesLayout(geometry, layout) : null);
        return InspectReference(geometry, spatial, extent, inspection, null);
    }

    private static SpatialValueInspection InspectReference(Geometry geometry, SpatialDescriptor spatial,
        SpatialExtent? extent, SpatialValueInspection inspection, string? inheritedCrs)
    {
        var observed = ObservedCrs(geometry, spatial.Encoding, inheritedCrs);
        var match = MatchDeclaredCrs(spatial.Crs, observed);
        if (match == false) return inspection with { ViolationCode = "SPATIAL_CRS_MISMATCH" };
        var crs = spatial.Crs ?? observed;
        if (IsProjectedGeography(spatial, crs, observed))
            return inspection with { ViolationCode = "SPATIAL_CRS_PROJECTED" };
        if (match is null) return inspection with { DiagnosticCode = "SPATIAL_CRS_UNRESOLVED" };
        if (geometry is GeometryCollection { NumGeometries: > 0 } collection)
            return InspectCollection(collection, spatial, extent, inspection, observed);
        return InspectLeafBounds(geometry, spatial, extent, inspection, crs);
    }

    private static string? ObservedCrs(Geometry geometry, SpatialEncoding? encoding, string? inheritedCrs)
        => encoding == SpatialEncoding.GeoJson ? "OGC:CRS84"
            : geometry.SRID > 0 ? $"EPSG:{geometry.SRID}" : inheritedCrs;

    private static bool? MatchDeclaredCrs(string? declared, string? observed)
        => observed is not null && declared is not null ? SpatialCrs.Match(declared, observed) : true;

    private static bool IsProjectedGeography(SpatialDescriptor spatial, string? crs, string? observed)
        => spatial.Model == SpatialModel.Geography
            && (SpatialCrs.IsGeographic(crs) == false || SpatialCrs.IsGeographic(observed) == false);

    private static SpatialValueInspection InspectLeafBounds(Geometry geometry, SpatialDescriptor spatial,
        SpatialExtent? extent, SpatialValueInspection inspection, string? crs)
    {
        if (spatial.Model == SpatialModel.Geography && SpatialCrs.IsGeographic(crs) is null)
            inspection = inspection with { DiagnosticCode = "SPATIAL_CRS_UNRESOLVED" };
        inspection = InspectColumnBounds(geometry, spatial, inspection);
        return extent is not null && inspection.ViolationCode is null
            ? InspectExtentBounds(geometry, spatial, extent, inspection, crs) : inspection;
    }

    private static SpatialValueInspection InspectCollection(GeometryCollection collection, SpatialDescriptor spatial,
        SpatialExtent? extent, SpatialValueInspection inspection, string? observed)
    {
        for (var index = 0; index < collection.NumGeometries; index++)
        {
            var member = InspectReference(collection.GetGeometryN(index), spatial, extent, inspection, observed);
            if (member.ViolationCode is not null) return member;
            inspection = inspection with { DiagnosticCode = inspection.DiagnosticCode ?? member.DiagnosticCode };
        }
        return inspection;
    }

    private static SpatialValueInspection InspectColumnBounds(Geometry geometry, SpatialDescriptor spatial,
        SpatialValueInspection inspection)
    {
        if (spatial.BoundingBox is not { } bounds) return inspection;
        if (spatial.Crs is null && spatial.Encoding != SpatialEncoding.GeoJson)
            return inspection with { DiagnosticCode = "SPATIAL_CRS_UNRESOLVED" };
        return !SpatialBounds.Ordered(bounds) || !geometry.Coordinates.All(coordinate => Within(coordinate, bounds))
            ? inspection with { ViolationCode = "SPATIAL_BBOX_VIOLATION" } : inspection;
    }

    private static SpatialValueInspection InspectExtentBounds(Geometry geometry, SpatialDescriptor spatial,
        SpatialExtent extent, SpatialValueInspection inspection, string? crs)
    {
        foreach (var coordinate in geometry.Coordinates)
        {
            if (!TryTransform(coordinate, crs, extent.Crs, spatial.Encoding, out var transformed))
                return inspection with { DiagnosticCode = "SPATIAL_EXTENT_TRANSFORM_UNAVAILABLE" };
            if (!Within(transformed, extent.BoundingBox))
                return inspection with { ViolationCode = "SPATIAL_EXTENT_VIOLATION" };
        }
        return inspection;
    }

    private static bool Within(Coordinate coordinate, IReadOnlyList<double> bounds)
    {
        if (!SpatialBounds.Ordered(bounds)) return false;
        var values = new[] { coordinate.X, coordinate.Y, coordinate.Z, coordinate.M };
        var axes = bounds.Count / 2;
        return Enumerable.Range(0, axes).All(axis => double.IsFinite(values[axis])
            && values[axis] >= bounds[axis] && values[axis] <= bounds[axis + axes]);
    }

    private static bool TryTransform(Coordinate coordinate, string? source, string target, SpatialEncoding? encoding,
        out Coordinate transformed)
    {
        transformed = coordinate;
        if (source is not null && source == target) return true;
        var from = SpatialCrs.Identity(source);
        var to = SpatialCrs.Identity(target);
        if (from is null || to is null) return false;
        if (from == to) return true;
        if (!SupportsTransformation(from) || !SupportsTransformation(to)) return false;
        var (longitude, latitude) = ToLongitudeLatitude(coordinate, from, encoding);
        return FromLongitudeLatitude(longitude, latitude, to, out transformed);
    }

    private static bool SupportsTransformation(string crs)
        => crs is "OGC:CRS84" or "EPSG:4326" or "EPSG:4979" or "EPSG:3857";

    private static (double Longitude, double Latitude) ToLongitudeLatitude(
        Coordinate coordinate, string source, SpatialEncoding? encoding)
    {
        if ((source is "EPSG:4326" or "EPSG:4979") && encoding != SpatialEncoding.GeoJson)
            return (coordinate.Y, coordinate.X);
        if (source == "EPSG:3857")
        {
            var longitude = coordinate.X / WebMercatorRadius * 180 / Math.PI;
            var latitude = ((2 * Math.Atan(Math.Exp(coordinate.Y / WebMercatorRadius))) - (Math.PI / 2)) * 180 / Math.PI;
            return (longitude, latitude);
        }
        return (coordinate.X, coordinate.Y);
    }

    private static bool FromLongitudeLatitude(double longitude, double latitude, string target, out Coordinate transformed)
    {
        if (target is "EPSG:4326" or "EPSG:4979")
        {
            transformed = new Coordinate(latitude, longitude);
        }
        else if (target == "OGC:CRS84")
        {
            transformed = new Coordinate(longitude, latitude);
        }
        else
        {
            if (Math.Abs(latitude) >= 90)
            {
                transformed = new Coordinate(longitude, latitude);
                return false;
            }
            transformed = new Coordinate(WebMercatorRadius * longitude * Math.PI / 180,
                WebMercatorRadius * Math.Log(Math.Tan((Math.PI / 4) + (latitude * Math.PI / 360))));
        }
        return true;
    }

    private static bool MatchesLayout(Geometry geometry, SpatialAxisLayout layout) => geometry switch
    {
        Point point => MatchesLayout(point.CoordinateSequence, layout),
        LineString line => MatchesLayout(line.CoordinateSequence, layout),
        Polygon polygon => MatchesLayout(polygon.ExteriorRing.CoordinateSequence, layout)
            && Enumerable.Range(0, polygon.NumInteriorRings)
                .All(index => MatchesLayout(polygon.GetInteriorRingN(index).CoordinateSequence, layout)),
        GeometryCollection collection => Enumerable.Range(0, collection.NumGeometries)
            .All(index => MatchesLayout(collection.GetGeometryN(index), layout)),
        _ => false
    };

    private static bool MatchesLayout(CoordinateSequence sequence, SpatialAxisLayout layout)
    {
        var hasZ = layout is SpatialAxisLayout.XYZ or SpatialAxisLayout.XYZM;
        var hasM = layout is SpatialAxisLayout.XYM or SpatialAxisLayout.XYZM;
        if (sequence.HasZ != hasZ || sequence.HasM != hasM) return false;
        for (var index = 0; index < sequence.Count; index++)
        {
            if ((hasZ && !double.IsFinite(sequence.GetZ(index))) || (hasM && !double.IsFinite(sequence.GetM(index))))
                return false;
        }
        return true;
    }
}
