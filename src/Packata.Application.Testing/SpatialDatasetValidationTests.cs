using System.Text;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Execution;
using Packata.Core.Reading;
using Packata.ResourceReaders;

namespace Packata.Application.Testing;

public sealed class SpatialDatasetValidationTests
{
    [Test]
    public async Task Each_input_has_independent_subtype_counts_and_record_numbers()
    {
        var field = new DataField("shape", "geometry")
        {
            Spatial = new(SpatialModel.Geometry, Crs: "EPSG:28992", Encoding: SpatialEncoding.Wkt)
            { SubTypes = [SpatialSubtype.Polygon, SpatialSubtype.MultiPolygon], AxisLayout = SpatialAxisLayout.XY }
        };
        var endpoint = new DataEndpoint("local", null, EndpointKind.File, null,
            new PathLocation(["valid.csv", "mixed.csv"]),
            new DataFormat("csv", Options: new Dictionary<string, object?> { ["lineTerminator"] = "\n" }));
        var asset = new DataAsset("places", "places", null, null, AssetKind.Table,
            new([field, new("label", "string")]), [new("local")]);
        var contract = new DataContract(new("places"), new(), [asset], [endpoint], new());
        var service = new DatasetValidationService(new ResourceReaderFactory(new SpatialStreams()));

        var report = await service.ValidateAsync(contract, DatasetValidationChecks.Both);
        var results = report.Results.Where(result => result.Descriptor.ExecutionId.EndsWith(":spatial-subtype", StringComparison.Ordinal)).ToArray();
        Assert.That(results.Select(result => result.Outcome), Is.EqualTo(new[] { RuleOutcome.Passed, RuleOutcome.Failed }));
        Assert.That(results.Select(result => result.Measurement.Value!.ToObject()), Is.EqualTo(new long[] { 0, 1 }));
        Assert.That(results.Select(result => result.Measurement.Population), Is.EqualTo(new long[] { 1, 2 }));
        var evidence = (Dictionary<string, object?>)results[1].Measurement.Evidence.Single().Value.ToObject()!;
        Assert.That(evidence["file"], Is.EqualTo("mixed.csv"));
        Assert.That(evidence["record"], Is.EqualTo(2L));
    }

    private sealed class SpatialStreams : IEndpointStreamResolver
    {
        public ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default)
        {
            var data = "shape,label\n\"POLYGON ((0 0,1 0,1 1,0 0))\",valid\n";
            if (Path.GetFileName(path) == "mixed.csv") data += "POINT (0 0),invalid\n";
            return ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(data)));
        }
    }
}
