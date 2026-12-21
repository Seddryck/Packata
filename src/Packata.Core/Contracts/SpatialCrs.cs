using System.Text.Json;

namespace Packata.Core.Contracts;

/// <summary>Recognizes CRS identities and coordinate conventions supported by local validation.</summary>
internal static class SpatialCrs
{
    internal static string? Identity(string? crs)
    {
        if (string.IsNullOrWhiteSpace(crs)) return null;
        if (crs.TrimStart().StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(crs);
                if (document.RootElement.TryGetProperty("id", out var id)
                    && id.TryGetProperty("authority", out var authority)
                    && id.TryGetProperty("code", out var code))
                    return Identity(authority.GetString() + ":" + code.ToString());
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException) { }
            return null;
        }
        var parts = crs.Split(':');
        if (parts.Length == 7 && crs.StartsWith("urn:ogc:def:crs:", StringComparison.OrdinalIgnoreCase))
            return (parts[4] + ":" + parts[6]).ToUpperInvariant();
        return parts.Length == 2 ? crs.ToUpperInvariant() : null;
    }

    internal static bool? IsGeographic(string? crs)
    {
        if (crs?.TrimStart().StartsWith('{') == true)
        {
            try
            {
                using var document = JsonDocument.Parse(crs);
                if (document.RootElement.TryGetProperty("type", out var type))
                {
                    if (type.GetString() is "GeodeticCRS" or "DerivedGeodeticCRS"
                        && document.RootElement.TryGetProperty("coordinate_system", out var system)
                        && system.TryGetProperty("subtype", out var subtype))
                        return subtype.GetString() == "ellipsoidal";
                    return type.GetString() switch
                    {
                        "GeographicCRS" or "DerivedGeographicCRS" => true,
                        "ProjectedCRS" or "DerivedProjectedCRS" or "EngineeringCRS" or "VerticalCRS" => false,
                        _ => null
                    };
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException) { }
        }
        var identity = Identity(crs);
        if (identity is not null && identity.StartsWith("EPSG:", StringComparison.Ordinal)
            && int.TryParse(identity.AsSpan(5), out var code)
            && (code is >= 32601 and <= 32660 or >= 32701 and <= 32760))
            return false;
        return identity switch
        {
            "OGC:CRS84" or "EPSG:4326" or "EPSG:4258" or "EPSG:4269" or "EPSG:4979" => true,
            "EPSG:3857" or "EPSG:28992" or "EPSG:27700" or "EPSG:2154" or "EPSG:3035" or "EPSG:4978" => false,
            _ => null
        };
    }

    internal static bool? Match(string? declared, string? observed)
    {
        var left = Identity(declared);
        var right = Identity(observed);
        if (left is null || right is null) return null;
        if (left == right) return true;
        if (left.StartsWith("EPSG:", StringComparison.Ordinal) && right.StartsWith("EPSG:", StringComparison.Ordinal))
            return false;
        if (IsGeographic(left) is not null && IsGeographic(right) is not null)
            return false;
        return null;
    }
}
