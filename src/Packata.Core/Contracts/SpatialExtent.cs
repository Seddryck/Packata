namespace Packata.Core.Contracts;

/// <summary>Declared two-dimensional dataset coverage. Bounds use the CRS axis order.</summary>
public sealed record SpatialExtent(IReadOnlyList<double> BoundingBox, string Crs, bool CrsDefaulted = false)
{
    private IReadOnlyList<double> boundingBox = Array.AsReadOnly(BoundingBox.ToArray());

    public IReadOnlyList<double> BoundingBox
    {
        get => boundingBox;
        init => boundingBox = Array.AsReadOnly(value.ToArray());
    }

    public string? DeclaredCrs => CrsDefaulted ? null : Crs;
}
