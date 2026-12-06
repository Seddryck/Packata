using NetTopologySuite.Geometries;
using Packata.Core;
using Packata.Core.Contracts;
using Packata.ResourceReaders;

namespace Packata.ExtendedTypes;

internal static class NetTopologySuiteProfile
{
    internal static Type? SelectType(DataField field)
    {
        var logicalType = field.LogicalType?.Trim().ToLowerInvariant();
        if (logicalType is not ("geopoint" or "geojson" or "geometry" or "geography")) return null;

        ValidateDeclaration(field);
        return logicalType switch
        {
            "geopoint" => typeof(Point),
            "geojson" => SelectGeoJsonType(field.Format),
            _ => SelectGeometryType(field)
        };
    }

    private static void ValidateDeclaration(DataField field)
    {
        var resolution = FieldTypeResolver.Resolve(field, TypeMappingOptions.Strict);
        var error = resolution.Diagnostics.FirstOrDefault(diagnostic =>
            diagnostic.Target == TypeMappingTarget.Source && diagnostic.Severity == TypeMappingSeverity.Error);
        if (error is not null)
            throw new NotSupportedException($"NetTopologySuite cannot bind field '{field.Name}'. {error.Message}");
    }

    private static Type? SelectGeoJsonType(string? format)
        => string.Equals(format?.Trim(), "topojson", StringComparison.OrdinalIgnoreCase) ? null : typeof(Geometry);

    private static Type SelectGeometryType(DataField field)
    {
        var spatial = field.Spatial;
        if (spatial is not null && SpatialGeometryDecoder.Supports(spatial.Encoding))
        {
            if (spatial.Encoding == SpatialEncoding.GeoJson && spatial.AxisLayout is SpatialAxisLayout.XYM or SpatialAxisLayout.XYZM)
                throw new NotSupportedException($"NetTopologySuite cannot bind field '{field.Name}': GeoJSON does not support measures.");
            return GetGeometryType(spatial.SingleSubtype);
        }

        var encoding = spatial?.Encoding?.ToString() ?? "unspecified";
        throw new NotSupportedException($"NetTopologySuite has no binding for field '{field.Name}' with encoding '{encoding}'.");
    }

    internal static Geometry DecodeWkb(DataField field, byte[] bytes)
    {
        Geometry geometry;
        try
        {
            geometry = SpatialGeometryDecoder.Decode(bytes, field.Spatial!);
        }
        catch (Exception error) when (error is FormatException or NotSupportedException or ArgumentException)
        {
            throw new FormatException($"Spatial field '{field.Name}' contains invalid WKB.", error);
        }

        ValidateValue(field, geometry);
        return geometry;
    }

    internal static void ValidateValue(DataField field, object value)
    {
        if (field.Spatial is not { Model: SpatialModel.Geometry or SpatialModel.Geography } spatial
            || value is not Geometry geometry) return;
        var inspection = SpatialGeometryDecoder.InspectGeometry(geometry, spatial);
        var allowed = spatial.AllowedSubtypes;
        if (inspection.Subtype is not { } actual || (allowed.Count > 0 && !allowed.Contains(actual)))
            throw new FormatException($"Spatial field '{field.Name}' expects {string.Join(", ", allowed)}; found {geometry.GeometryType}.");
        if (inspection.AxisLayoutMatches == false)
            throw new FormatException($"Spatial field '{field.Name}' requires the {spatial.AxisLayout} coordinate layout.");
    }

    private static Type GetGeometryType(SpatialSubtype? subtype) => subtype switch
    {
        SpatialSubtype.Point => typeof(Point),
        SpatialSubtype.LineString => typeof(LineString),
        SpatialSubtype.Polygon => typeof(Polygon),
        SpatialSubtype.MultiPoint => typeof(MultiPoint),
        SpatialSubtype.MultiLineString => typeof(MultiLineString),
        SpatialSubtype.MultiPolygon => typeof(MultiPolygon),
        SpatialSubtype.GeometryCollection => typeof(GeometryCollection),
        _ => typeof(Geometry)
    };
}
