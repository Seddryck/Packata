namespace Packata.Core.Contracts;

public enum SpatialModel
{
    Unspecified,
    Geometry,
    Geography
}

public enum SpatialSubtype
{
    Point,
    LineString,
    Polygon,
    MultiPoint,
    MultiLineString,
    MultiPolygon,
    GeometryCollection
}

/// <summary>Ordinates present in each position, independent of CRS axis order.</summary>
public enum SpatialAxisLayout
{
    XY,
    XYZ,
    XYM,
    XYZM
}

public enum SpatialEncoding
{
    Wkt,
    Wkb,
    GeoJson,
    TopoJson,
    Ewkt,
    Ewkb
}

public enum SpatialContent
{
    Geometry,
    GeoJsonValue,
    Topology
}

/// <summary>Declared spatial meaning and encoding, independent of the CLR value and physical storage type.</summary>
public sealed record SpatialDescriptor(
    SpatialModel Model = SpatialModel.Unspecified,
    SpatialSubtype? SubType = null,
    string? Crs = null,
    int? Dimensions = null,
    SpatialEncoding? Encoding = null,
    SpatialContent Content = SpatialContent.Geometry,
    string? Algorithm = null,
    string? Orientation = null,
    double? Epoch = null)
{
    // SubType keeps the scalar declaration. SubTypes keeps the original array shape and order.
    private IReadOnlyList<SpatialSubtype>? subTypes;

    public IReadOnlyList<SpatialSubtype>? SubTypes
    {
        get => subTypes;
        init => subTypes = value is null ? null : Array.AsReadOnly(value.ToArray());
    }

    public SpatialSubtype? SingleSubtype => SubTypes is { Count: 1 } ? SubTypes[0] : SubTypes is null ? SubType : null;

    public IReadOnlyList<SpatialSubtype> AllowedSubtypes => SubTypes ?? (SubType is { } subtype ? [subtype] : []);

    public SpatialAxisLayout? AxisLayout { get; init; }

    /// <summary>Identifies the per-field transport for WKB bytes in delimited text.</summary>
    /// <value>Hex or Base64, when declared.</value>
    public string? TextTransport { get; init; }

    public int? CoordinateCount => AxisLayout switch
    {
        SpatialAxisLayout.XY => 2,
        SpatialAxisLayout.XYZ or SpatialAxisLayout.XYM => 3,
        SpatialAxisLayout.XYZM => 4,
        _ => Dimensions
    };

    private IReadOnlyList<double>? boundingBox;

    public IReadOnlyList<double>? BoundingBox
    {
        get => boundingBox;
        init => boundingBox = value is null ? null : Array.AsReadOnly(value.ToArray());
    }
}

/// <summary>Source identity qualifying a native physical type. Custom-property attribution is preserved separately.</summary>
public sealed record PhysicalTypeContext(string? Provider = null, string? Dialect = null, string? Server = null);
