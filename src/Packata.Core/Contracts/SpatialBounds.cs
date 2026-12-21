namespace Packata.Core.Contracts;

internal static class SpatialBounds
{
    internal static bool Accepts(SpatialAxisLayout? layout, int length) => length switch
    {
        4 => true,
        6 => layout is null or SpatialAxisLayout.XYZ or SpatialAxisLayout.XYZM,
        8 => layout is null or SpatialAxisLayout.XYZM,
        _ => false
    };

    internal static bool Ordered(IReadOnlyList<double> bounds)
        => bounds.Count is 4 or 6 or 8 && bounds.All(double.IsFinite)
            && Enumerable.Range(0, bounds.Count / 2).All(axis => bounds[axis] <= bounds[axis + (bounds.Count / 2)]);

    internal static bool GeographicRange(IReadOnlyList<double> bounds, string? crs)
    {
        if (!Ordered(bounds)) return false;
        var longitudeAxis = SpatialCrs.Identity(crs) switch
        {
            "OGC:CRS84" => 0,
            "EPSG:4326" or "EPSG:4979" => 1,
            _ => -1
        };
        if (longitudeAxis < 0) return true;
        var latitudeAxis = 1 - longitudeAxis;
        var width = bounds.Count / 2;
        return bounds[longitudeAxis] >= -180 && bounds[longitudeAxis + width] <= 180
            && bounds[latitudeAxis] >= -90 && bounds[latitudeAxis + width] <= 90;
    }
}
