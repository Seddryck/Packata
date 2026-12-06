using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Packata.Core.Contracts;
using Packata.Core.Execution;

namespace Packata.ResourceReaders;

/// <summary>Decodes spatial values independently of the CLR representation selected for a reader.</summary>
internal static class SpatialGeometryDecoder
{
    internal static SpatialValueInspection Inspect(object value, SpatialDescriptor spatial)
    {
        try
        {
            return InspectGeometry(Decode(value, spatial), spatial);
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
        if (spatial.Encoding is not (SpatialEncoding.Wkt or SpatialEncoding.Ewkt))
            throw new NotSupportedException("The spatial encoding has no decoder.");
        if (value is not string text)
            throw new NotSupportedException("The source did not expose a WKT string.");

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

    internal static SpatialValueInspection InspectGeometry(Geometry geometry, SpatialDescriptor spatial)
    {
        if (!Enum.TryParse<SpatialSubtype>(geometry.GeometryType, out var subtype))
            return default;
        return new(subtype, spatial.AxisLayout is { } layout ? MatchesLayout(geometry, layout) : null);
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
        => sequence.HasZ == (layout is SpatialAxisLayout.XYZ or SpatialAxisLayout.XYZM)
            && sequence.HasM == (layout is SpatialAxisLayout.XYM or SpatialAxisLayout.XYZM);
}
