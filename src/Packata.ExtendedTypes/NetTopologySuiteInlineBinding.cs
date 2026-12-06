using NetTopologySuite.Geometries;
using Packata.ResourceReaders;

namespace Packata.ExtendedTypes;

/// <summary>Binds inline geopoint fields to NetTopologySuite points.</summary>
public sealed class NetTopologySuiteInlineBinding : IReaderBindingProvider
{
    /// <inheritdoc />
    public ReaderFieldBinding? TryBind(ReaderRepresentationRequest request)
        => InlineFieldBinding.IsGeoPoint(request.Field) && request.RuntimeType == typeof(Point)
            ? new(request.RuntimeType, InlineFieldBinding.GeoPoint(request.Field, point => new Point(point.Longitude, point.Latitude)))
            : null;
}
