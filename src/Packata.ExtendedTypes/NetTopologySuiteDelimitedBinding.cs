using NetTopologySuite.Geometries;
using Packata.Core;
using Packata.Core.Contracts;
using Packata.ResourceReaders;
using PocketCsvReader.Configuration;
using PocketCsvReader.NetTopologySuite;

namespace Packata.ExtendedTypes;

/// <summary>Binds NetTopologySuite spatial fields in PocketCsvReader.</summary>
public sealed class NetTopologySuiteDelimitedBinding : IReaderBindingProvider
{
    private static readonly DelimitedFieldBinding Binding =
        new(BindField, parsers => parsers.UseNetTopologySuite());
    private static readonly Type[] SupportedGeometryTypes =
    [
        typeof(Geometry), typeof(Point), typeof(LineString), typeof(Polygon),
        typeof(MultiPoint), typeof(MultiLineString), typeof(MultiPolygon), typeof(GeometryCollection)
    ];

    /// <inheritdoc />
    public ReaderFieldBinding? TryBind(ReaderRepresentationRequest request)
    {
        if (request.IsWkb) return null;
        var logicalType = request.Field.LogicalType?.Trim().ToLowerInvariant();
        var supported = logicalType switch
        {
            "geopoint" => request.RuntimeType == typeof(Point),
            "geojson" => request.Format?.Trim().Equals("topojson", StringComparison.OrdinalIgnoreCase) != true
                && SupportedGeometryTypes.Contains(request.RuntimeType),
            "geometry" or "geography" => SpatialGeometryDecoder.Supports(request.Encoding)
                && SupportedGeometryTypes.Contains(request.RuntimeType),
            _ => false
        };
        return supported ? new(request.RuntimeType, Binding) : null;
    }

    private static void BindField(ISchemaDescriptorBuilder schema, DataField field, Type type)
    {
        var logicalType = field.LogicalType!.Trim().ToLowerInvariant();
        if (logicalType == "geopoint")
        {
            var format = DelimitedSpatialFields.GetGeoPointFormat(field);
            schema.WithCustomField(type, field.Name, builder => builder.WithDataSourceTypeName(logicalType)
                .WithParser<Point>(text =>
                {
                    var point = GeoPointParser.Parse(text, format);
                    return new Point(point.Longitude, point.Latitude);
                }));
            return;
        }

        if (logicalType == "geojson")
        {
            schema.WithCustomField(type, field.Name,
                builder => builder.WithDataSourceTypeName(logicalType).WithFormat("geojson"));
            return;
        }

        if (type == typeof(Point)) BindGeometry<Point>(schema, field, logicalType);
        else if (type == typeof(LineString)) BindGeometry<LineString>(schema, field, logicalType);
        else if (type == typeof(Polygon)) BindGeometry<Polygon>(schema, field, logicalType);
        else if (type == typeof(MultiPoint)) BindGeometry<MultiPoint>(schema, field, logicalType);
        else if (type == typeof(MultiLineString)) BindGeometry<MultiLineString>(schema, field, logicalType);
        else if (type == typeof(MultiPolygon)) BindGeometry<MultiPolygon>(schema, field, logicalType);
        else if (type == typeof(GeometryCollection)) BindGeometry<GeometryCollection>(schema, field, logicalType);
        else BindGeometry<Geometry>(schema, field, logicalType);
    }

    private static void BindGeometry<T>(ISchemaDescriptorBuilder schema, DataField field, string logicalType)
        where T : Geometry
    {
        schema.WithField(typeof(T), field.Name, builder => builder.WithDataSourceTypeName(logicalType)
            .WithParser<T>(text =>
            {
                var geometry = SpatialGeometryDecoder.Decode(text.ToString(), field.Spatial!);
                return geometry as T ?? throw new FormatException($"Spatial field '{field.Name}' expects {typeof(T).Name}; found {geometry.GeometryType}.");
            }));
    }
}
