using System.Text.Json;
using Packata.Core.Contracts;

namespace Packata.OpenDataContract.Mapping;

internal static class SpatialExtentMapper
{
    private const string DefaultCrs = "OGC:CRS84";

    internal static SpatialExtent? Map(SchemaObject schema, bool enabled, ICollection<MappingDiagnostic> diagnostics)
    {
        if (!schema.HasSpatialExtent) return null;
        var path = $"schema/{schema.Name}/spatialExtent";
        if (!enabled)
            return Invalid(diagnostics, path, "spatialExtent requires the opt-in RFC-0048 profile.");
        try
        {
            return Map(JsonSerializer.SerializeToElement(schema.SpatialExtent), path, diagnostics);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or NotSupportedException)
        {
            return Invalid(diagnostics, path, "spatialExtent must contain a bbox of four finite numbers and an optional CRS string.");
        }
    }

    internal static SpatialExtent? Map(JsonElement value, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.Object)
            return Invalid(diagnostics, path, "spatialExtent must be an object with a bbox and optional crs.");
        if (value.EnumerateObject().Any(member => member.Name is not ("bbox" or "crs")))
            return Invalid(diagnostics, path, "spatialExtent supports only bbox and crs.");

        var crs = ReadCrs(value, path, diagnostics, out var validCrs);
        if (!validCrs) return null;
        var bounds = ReadBounds(value);
        if (bounds is null)
            return Invalid(diagnostics, path + "/bbox", "Dataset bbox must contain exactly four finite numbers in CRS axis order.");

        var effectiveCrs = crs ?? DefaultCrs;
        var issue = BoundsIssue(bounds, effectiveCrs);
        return issue is null ? new(bounds, effectiveCrs, CrsDefaulted: crs is null) : Invalid(diagnostics, path + "/bbox", issue);
    }

    private static string? ReadCrs(JsonElement value, string path, ICollection<MappingDiagnostic> diagnostics, out bool valid)
    {
        valid = true;
        if (!value.TryGetProperty("crs", out var element)) return null;
        var crs = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        if (SpatialRfc0048Mapper.CheckCrs("spatialExtent", declared: true, crs) is not { } issue) return crs;
        Invalid(diagnostics, path + "/crs", issue.Message);
        valid = false;
        return null;
    }

    private static double[]? ReadBounds(JsonElement value)
    {
        if (!value.TryGetProperty("bbox", out var bbox) || bbox.ValueKind != JsonValueKind.Array || bbox.GetArrayLength() != 4)
            return null;

        var bounds = new double[4];
        var index = 0;
        foreach (var coordinate in bbox.EnumerateArray())
        {
            if (coordinate.ValueKind != JsonValueKind.Number || !coordinate.TryGetDouble(out var number) || !double.IsFinite(number))
                return null;
            bounds[index++] = number;
        }
        return bounds;
    }

    private static string? BoundsIssue(double[] bounds, string crs)
    {
        if (bounds[0] > bounds[2] || bounds[1] > bounds[3])
            return "Each bbox lower bound must be at most its upper bound. Antimeridian-crossing extents are unsupported.";
        if (MatchesCrs(crs, "OGC", "CRS84") && !GeographicBounds(bounds, longitudeAxis: 0))
            return "OGC:CRS84 bbox values must be in longitude, latitude order and within ±180° longitude and ±90° latitude.";
        if (MatchesCrs(crs, "EPSG", "4326") && !GeographicBounds(bounds, longitudeAxis: 1))
            return "EPSG:4326 bbox values must be in latitude, longitude order and within ±90° latitude and ±180° longitude.";
        return null;
    }

    private static bool GeographicBounds(double[] bounds, int longitudeAxis)
    {
        var latitudeAxis = 1 - longitudeAxis;
        return bounds[longitudeAxis] >= -180 && bounds[longitudeAxis + 2] <= 180
            && bounds[latitudeAxis] >= -90 && bounds[latitudeAxis + 2] <= 90;
    }

    private static bool MatchesCrs(string crs, string authority, string code)
        => crs.Equals($"{authority}:{code}", StringComparison.OrdinalIgnoreCase)
            || (crs.StartsWith($"urn:ogc:def:crs:{authority}:", StringComparison.OrdinalIgnoreCase)
                && crs.EndsWith($":{code}", StringComparison.OrdinalIgnoreCase));

    private static SpatialExtent? Invalid(ICollection<MappingDiagnostic> diagnostics, string path, string message)
    {
        diagnostics.Add(new("SPATIAL_EXTENT", MappingSeverity.Error, path, message));
        return null;
    }
}
