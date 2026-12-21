using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Packata.Core.Contracts;

namespace Packata.OpenDataContract.Mapping;

internal static partial class SpatialRfc0048Mapper
{
    private const string AuthorityCode = "[A-Za-z][A-Za-z0-9._-]*:[A-Za-z0-9][A-Za-z0-9._-]*";
    private const string OgcUrn = "urn:ogc:def:crs:[A-Za-z][A-Za-z0-9._-]*:[A-Za-z0-9._-]*:[A-Za-z0-9][A-Za-z0-9._-]*";
    internal const string CrsPattern = "^(?:" + AuthorityCode + "|" + OgcUrn + "|[\\s]*\\{[\\s\\S]*\\}[\\s]*)$";

    [GeneratedRegex("^(?:" + AuthorityCode + "|" + OgcUrn + ")$", RegexOptions.CultureInvariant)]
    private static partial Regex CrsLocator();

    private static readonly HashSet<string> ProjJsonCrsTypes =
    [
        "GeographicCRS", "GeodeticCRS", "ProjectedCRS", "CompoundCRS", "BoundCRS", "VerticalCRS", "EngineeringCRS",
        "TemporalCRS", "ParametricCRS", "DerivedGeographicCRS", "DerivedGeodeticCRS", "DerivedProjectedCRS",
        "DerivedVerticalCRS", "DerivedEngineeringCRS", "DerivedTemporalCRS", "DerivedParametricCRS"
    ];

    private static readonly HashSet<string> Algorithms = ["spherical", "vincenty", "thomas", "andoyer", "karney"];
    private static readonly HashSet<string> OptionNames = ["subType", "crs", "dimensions", "encoding", "algorithm", "bbox", "orientation", "epoch"];

    internal static SpatialDescriptor? Map(string? type, IReadOnlyDictionary<string, object>? options, bool enabled,
        string path, ICollection<MappingDiagnostic> diagnostics, string? physicalType)
    {
        if (type is not ("geometry" or "geography")) return null;
        if (!enabled)
        {
            diagnostics.Add(new("SPATIAL_PROFILE", MappingSeverity.Error, path,
                "geometry and geography require the opt-in RFC-0048 profile. Official ODCS v3.2.0 does not define these logical types."));
            return null;
        }

        options ??= new Dictionary<string, object>();
        foreach (var key in options.Keys.Where(key => !OptionNames.Contains(key)))
            Error($"Unsupported spatial option '{key}' was retained in source metadata.", path, diagnostics);
        var crs = ReadCrs(type, options, path, diagnostics);
        var algorithm = Text(options, "algorithm", path, diagnostics);
        var orientation = Text(options, "orientation", path, diagnostics);
        var layout = AxisLayout(options, path, diagnostics);
        var (subtype, subtypes) = Subtypes(options, path, diagnostics);
        var encoding = EnumOption<SpatialEncoding>(options, "encoding", path, diagnostics);
        var epoch = Number(options, "epoch", path, diagnostics);
        var bbox = BoundingBox(options, path, diagnostics);
        var spatial = new SpatialDescriptor(type == "geometry" ? SpatialModel.Geometry : SpatialModel.Geography,
            subtype, crs, Encoding: encoding, Algorithm: algorithm, Orientation: orientation, Epoch: epoch)
        { AxisLayout = layout, SubTypes = subtypes, BoundingBox = bbox };
        CheckCoordinates(spatial, path, diagnostics);
        if (encoding == SpatialEncoding.GeoJson && crs is not null && SpatialCrs.Identity(crs) != "OGC:CRS84")
            Error("GeoJSON requires OGC:CRS84.", path, diagnostics);
        CheckInterpretation(spatial, path, diagnostics);
        CheckEncodingHint(options, physicalType, path, diagnostics);
        return spatial;
    }

    private static string? ReadCrs(string type, IReadOnlyDictionary<string, object> options, string path,
        ICollection<MappingDiagnostic> diagnostics)
    {
        var hasCrs = options.TryGetValue("crs", out var crsValue);
        var crs = crsValue as string;
        if (!hasCrs && options.GetValueOrDefault("encoding") is not ("ewkt" or "ewkb"))
            diagnostics.Add(new("SPATIAL_CRS_UNSPECIFIED", MappingSeverity.Warning, path + "/logicalTypeOptions/crs", "Spatial CRS is unspecified."));
        if (CheckCrs(type, hasCrs, crs) is { } issue)
            diagnostics.Add(new(issue.Code, MappingSeverity.Error, path + "/logicalTypeOptions/crs", issue.Message));
        return crs;
    }

    private static void CheckEncodingHint(IReadOnlyDictionary<string, object> options, string? physicalType, string path,
        ICollection<MappingDiagnostic> diagnostics)
    {
        if (!RequiresEncodingHint(options.ContainsKey("encoding"), physicalType)) return;

        diagnostics.Add(new("SPATIAL_ENCODING_HINT", MappingSeverity.Warning, path + "/logicalTypeOptions/encoding",
            "Declare the serialization encoding for spatial values stored in a generic physical type."));
    }

    internal static bool RequiresEncodingHint(bool encodingDeclared, string? physicalType)
        => !encodingDeclared && physicalType?.Trim().ToUpperInvariant() is "STRING" or "BINARY" or "JSON";

    internal static (string Code, string Message)? CheckCrs(string type, bool declared, string? crs)
    {
        if (!declared)
            return null;
        if (string.IsNullOrWhiteSpace(crs))
            return ("SPATIAL_CRS_MALFORMED", "Spatial CRS must be a non-empty string.");
        if (crs.TrimStart().StartsWith('{'))
        {
            if (!IsProjJson(crs)) return ("SPATIAL_CRS_MALFORMED", "Inline PROJJSON must contain a valid CRS JSON object.");
            return GeographicCrsIssue(type, crs);
        }
        if (crs.StartsWith("srid:", StringComparison.OrdinalIgnoreCase)
            || crs.StartsWith("projjson:", StringComparison.OrdinalIgnoreCase)
            || crs.Contains("://", StringComparison.Ordinal)
            || (crs.StartsWith("urn:", StringComparison.OrdinalIgnoreCase)
                && !crs.StartsWith("urn:ogc:def:crs:", StringComparison.OrdinalIgnoreCase)))
        {
            return ("SPATIAL_CRS_UNSUPPORTED", "Use an authority code, OGC CRS URN, or inline PROJJSON for the spatial CRS.");
        }
        if (CrsLocator().IsMatch(crs) && !char.IsWhiteSpace(crs[^1])) return GeographicCrsIssue(type, crs);
        return ("SPATIAL_CRS_MALFORMED", "Use a valid authority code, OGC CRS URN, or inline PROJJSON for the spatial CRS.");
    }

    private static (string Code, string Message)? GeographicCrsIssue(string type, string crs)
        => type == "geography" && SpatialCrs.IsGeographic(crs) == false
            ? ("SPATIAL_CRS_PROJECTED", "Geography requires a geographic CRS.") : null;

    private static bool IsProjJson(string crs)
    {
        try
        {
            using var json = JsonDocument.Parse(crs);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String || type.GetString() is not { } kind
                || !ProjJsonCrsTypes.Contains(kind)) return false;
            if (kind == "BoundCRS")
            {
                return root.TryGetProperty("source_crs", out _) && root.TryGetProperty("target_crs", out _)
                    && root.TryGetProperty("transformation", out _);
            }
            return root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(name.GetString());
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void CheckCoordinates(SpatialDescriptor spatial, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (spatial.BoundingBox is not { } bbox) return;
        if (!SpatialBounds.Accepts(spatial.AxisLayout, bbox.Count))
            Error("Spatial bbox must have 4, 6 or 8 bounds compatible with the declared axes.", path, diagnostics);
        else if (!SpatialBounds.Ordered(bbox))
            Error("Spatial bbox lower bounds must not exceed upper bounds.", path, diagnostics);
        else if (!SpatialBounds.GeographicRange(bbox, spatial.Crs ?? (spatial.Encoding == SpatialEncoding.GeoJson ? "OGC:CRS84" : null)))
            Error("Spatial bbox longitude and latitude must be within the CRS axis ranges.", path, diagnostics);
    }

    private static void CheckInterpretation(SpatialDescriptor spatial, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (spatial.Algorithm is { } algorithm && (!Algorithms.Contains(algorithm) || spatial.Model != SpatialModel.Geography))
            Error("A spatial edge algorithm requires geography and a supported RFC-0048 algorithm.", path, diagnostics);
        if (spatial.Orientation is not (null or "counterclockwise")) Error("Spatial orientation must be counterclockwise.", path, diagnostics);
        if (spatial.Encoding == SpatialEncoding.TopoJson) Error("RFC-0048 does not define TopoJSON encoding.", path, diagnostics);
    }

    private static string? Text(IReadOnlyDictionary<string, object> options, string key, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (!options.TryGetValue(key, out var value)) return null;
        if (value is string text && !string.IsNullOrWhiteSpace(text)) return text;
        Error($"Spatial option '{key}' must be a non-empty string.", path, diagnostics);
        return null;
    }

    private static T? EnumOption<T>(IReadOnlyDictionary<string, object> options, string key, string path,
        ICollection<MappingDiagnostic> diagnostics)
        where T : struct, Enum
    {
        var text = Text(options, key, path, diagnostics);
        if (text is null) return null;
        if (Enum.TryParse<T>(text, true, out var parsed) && Enum.IsDefined(parsed)
            && text == parsed.ToString().ToLowerInvariant()) return parsed;
        Error($"Spatial option '{key}' has an unsupported value.", path, diagnostics);
        return null;
    }

    private static (SpatialSubtype? Scalar, IReadOnlyList<SpatialSubtype>? Array) Subtypes(
        IReadOnlyDictionary<string, object> options, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (!options.TryGetValue("subType", out var value)) return default;
        if (value is string && TrySubtype(value, out var scalar)) return (scalar, null);
        if (value is IEnumerable sequence and not (string or IDictionary))
        {
            var allowed = new List<SpatialSubtype>();
            foreach (var item in sequence)
            {
                if (!TrySubtype(item, out var subtype) || allowed.Contains(subtype))
                {
                    Error("Spatial subType arrays must contain only distinct RFC-0048 geometry subtypes.", path, diagnostics);
                    return default;
                }
                allowed.Add(subtype);
            }
            if (allowed.Count > 0) return (null, allowed);
        }
        Error("Spatial subType must be an RFC-0048 geometry subtype or a non-empty array of distinct subtypes.", path, diagnostics);
        return default;
    }

    private static bool TrySubtype(object? value, out SpatialSubtype subtype)
    {
        subtype = default;
        return value is string text && Enum.TryParse(text, out subtype)
            && Enum.IsDefined(subtype) && text == subtype.ToString();
    }

    private static SpatialAxisLayout? AxisLayout(IReadOnlyDictionary<string, object> options, string path,
        ICollection<MappingDiagnostic> diagnostics)
    {
        if (!options.TryGetValue("dimensions", out var value)) return null;
        if (value is string text && text is "XY" or "XYZ" or "XYM" or "XYZM")
            return Enum.Parse<SpatialAxisLayout>(text);
        Error("Spatial dimensions must be XY, XYZ, XYM, or XYZM. Replace legacy 2 with XY and 4 with XYZM. For 3, choose XYZ (elevation) or XYM (measure).",
            path, diagnostics);
        return null;
    }

    private static double? Number(IReadOnlyDictionary<string, object> options, string key, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (!options.TryGetValue(key, out var value)) return null;
        if (value is not (null or string or bool) && double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number)) return number;
        Error($"Spatial option '{key}' must be a finite number.", path, diagnostics);
        return null;
    }

    private static IReadOnlyList<double>? BoundingBox(IReadOnlyDictionary<string, object> options, string path,
        ICollection<MappingDiagnostic> diagnostics)
    {
        if (!options.TryGetValue("bbox", out var value)) return null;
        if (value is not IEnumerable sequence || value is string)
        {
            Error("Spatial bbox must be an array of finite numbers.", path, diagnostics);
            return null;
        }
        var result = new List<double>();
        foreach (var item in sequence)
        {
            if (item is null or string or bool || !double.TryParse(Convert.ToString(item, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || !double.IsFinite(number))
            {
                Error("Spatial bbox must be an array of finite numbers.", path, diagnostics);
                return null;
            }
            result.Add(number);
        }
        return result;
    }

    private static void Error(string message, string path, ICollection<MappingDiagnostic> diagnostics)
        => diagnostics.Add(new("SPATIAL_OPTIONS", MappingSeverity.Error, path + "/logicalTypeOptions", message));
}
