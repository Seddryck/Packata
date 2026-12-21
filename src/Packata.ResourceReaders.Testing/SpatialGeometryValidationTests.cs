using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NUnit.Framework;
using Packata.Core.Contracts;

namespace Packata.ResourceReaders.Testing;

public sealed class SpatialGeometryValidationTests
{
    [TestCase("POINT (4 50)", "OGC:CRS84", SpatialEncoding.Wkt, null, null)]
    [TestCase("POINT (20 50)", "OGC:CRS84", SpatialEncoding.Wkt, "SPATIAL_BBOX_VIOLATION", null)]
    [TestCase("SRID=3857;POINT (4 50)", "OGC:CRS84", SpatialEncoding.Ewkt, "SPATIAL_CRS_MISMATCH", null)]
    [TestCase("POINT (4 50)", null, SpatialEncoding.Wkt, null, "SPATIAL_CRS_UNRESOLVED")]
    public void InspectSpatialMetadataAndBounds(string value, string? crs, SpatialEncoding encoding,
        string? violation, string? diagnostic)
    {
        var spatial = new SpatialDescriptor(SpatialModel.Geometry, Crs: crs, Encoding: encoding)
        { BoundingBox = [0, 40, 10, 60] };
        var inspected = SpatialGeometryDecoder.Inspect(value, spatial);
        Assert.That(inspected.Subtype, Is.EqualTo(SpatialSubtype.Point));
        Assert.That(inspected.ViolationCode, Is.EqualTo(violation));
        Assert.That(inspected.DiagnosticCode, Is.EqualTo(diagnostic));
    }

    [TestCase("EPSG:4326", null, null)]
    [TestCase("EPSG:3857", "SPATIAL_CRS_MISMATCH", null)]
    [TestCase(null, null, null)]
    public void EmbeddedEwkbCrsIsComparedToDeclaration(string? crs, string? violation, string? diagnostic)
    {
        var geometry = new WKTReader().Read("SRID=4326;POINT (50 4)");
        var bytes = new WKBWriter(ByteOrder.LittleEndian, true).Write(geometry);
        var spatial = new SpatialDescriptor(SpatialModel.Geography, Crs: crs, Encoding: SpatialEncoding.Ewkb);
        var inspection = SpatialGeometryDecoder.Inspect(bytes, spatial);
        Assert.That(inspection.Subtype, Is.EqualTo(SpatialSubtype.Point));
        Assert.That(inspection.ViolationCode, Is.EqualTo(violation));
        Assert.That(inspection.DiagnosticCode, Is.EqualTo(diagnostic));
    }

    [TestCase("SRID=4326;POINT (50 4)", null, null)]
    [TestCase("SRID=3857;POINT (4 50)", "SPATIAL_CRS_PROJECTED", null)]
    [TestCase("SRID=99999;POINT (4 50)", null, "SPATIAL_CRS_UNRESOLVED")]
    public void GeographyUsesEmbeddedEvidenceWithoutInventingDeclaredCrs(string value, string? violation, string? diagnostic)
    {
        var spatial = new SpatialDescriptor(SpatialModel.Geography, Encoding: SpatialEncoding.Ewkt);
        var result = SpatialGeometryDecoder.Inspect(value, spatial);
        Assert.That(result.ViolationCode, Is.EqualTo(violation));
        Assert.That(result.DiagnosticCode, Is.EqualTo(diagnostic));
        Assert.That(spatial.Crs, Is.Null);
    }

    [Test]
    public void EmbeddedCrsInCollectionMembersIsCheckedAgainstDeclaration()
    {
        var reader = new WKTReader();
        var collection = new GeometryFactory().CreateGeometryCollection([
            reader.Read("SRID=4326;POINT (50 4)"),
            reader.Read("SRID=3857;POINT (4 50)")]);
        var spatial = new SpatialDescriptor(SpatialModel.Geometry, Crs: "EPSG:4326", Encoding: SpatialEncoding.Ewkb);
        var inspected = SpatialGeometryDecoder.Inspect(collection, spatial);
        Assert.That(inspected.Subtype, Is.EqualTo(SpatialSubtype.GeometryCollection));
        Assert.That(inspected.ViolationCode, Is.EqualTo("SPATIAL_CRS_MISMATCH"));
    }

    [TestCase("""{"type":"Point","coordinates":[4,50]}""", null)]
    [TestCase("""{"type":"Point","coordinates":[20,50]}""", "SPATIAL_BBOX_VIOLATION")]
    public void GeoJsonUsesItsEncodingCrsForBounds(string value, string? violation)
    {
        var spatial = new SpatialDescriptor(SpatialModel.Geometry, Encoding: SpatialEncoding.GeoJson)
        { BoundingBox = [0, 40, 10, 60] };
        var inspected = SpatialGeometryDecoder.Inspect(value, spatial);
        Assert.That(inspected.ViolationCode, Is.EqualTo(violation));
        Assert.That(inspected.DiagnosticCode, Is.Null);
        Assert.That(spatial.Crs, Is.Null);
    }

    [TestCase("EPSG:4326", "POINT (50 4)", null, null)]
    [TestCase("EPSG:4326", "POINT (50 20)", "SPATIAL_EXTENT_VIOLATION", null)]
    [TestCase("EPSG:28992", "POINT (4 50)", null, "SPATIAL_EXTENT_TRANSFORM_UNAVAILABLE")]
    public void ExtentUsesTargetCrs(string crs, string value, string? violation, string? diagnostic)
    {
        var spatial = new SpatialDescriptor(SpatialModel.Geometry, Crs: crs, Encoding: SpatialEncoding.Wkt);
        var extent = new SpatialExtent([0, 40, 10, 60], "OGC:CRS84");
        var inspected = SpatialGeometryDecoder.InspectExtent(value, spatial, extent);
        Assert.That(inspected.ViolationCode, Is.EqualTo(violation));
        Assert.That(inspected.DiagnosticCode, Is.EqualTo(diagnostic));
    }
}
