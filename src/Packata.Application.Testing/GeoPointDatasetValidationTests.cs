using System.Text;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Execution;
using Packata.Core.Reading;
using Packata.DataPackage;
using Packata.DataPackage.Mapping;
using Packata.ResourceReaders;

namespace Packata.Application.Testing;

public sealed class GeoPointDatasetValidationTests
{
    [TestCase("default", "4.35, 50.85", "not a point")]
    [TestCase("array", "[4.35,50.85]", "[4.35,")]
    [TestCase("object", """{"lat":50.85,"lon":4.35}""", """{"lat":50.85,"lon":"4.35"}""")]
    public async Task Malformed_geopoints_fail_the_logical_type_check_with_bounded_raw_evidence(
        string format, string valid, string malformed)
    {
        var csv = "location\r\n" + Cell(malformed) + Cell(valid) + Cell("MISSING") + Cell(malformed);
        var contract = Contract(format, required: true);
        var service = new DatasetValidationService(new ResourceReaderFactory(new CsvStream(csv)));

        var structure = await service.ValidateAsync(contract, DatasetValidationChecks.Structure);
        Assert.That(structure.Results, Is.Not.Empty);
        Assert.That(structure.Results.All(result => result.Outcome == RuleOutcome.Passed), Is.True);

        var report = await service.ValidateAsync(contract, DatasetValidationChecks.Constraint, limits: new(MaxEvidence: 1));
        var logicalType = Finding(report, "logicalType");
        Assert.That(logicalType.Outcome, Is.EqualTo(RuleOutcome.Failed));
        Assert.That(logicalType.Descriptor.Target.FieldPath, Is.EqualTo(new[] { "location" }));
        Assert.That(logicalType.Measurement.Value!.ToObject(), Is.EqualTo(2L));
        Assert.That(logicalType.Measurement.Population, Is.EqualTo(4L));
        AssertEvidence(logicalType, 1, malformed);

        var requiredness = Finding(report, "required");
        Assert.That(requiredness.Measurement.Value!.ToObject(), Is.EqualTo(1L));
        AssertEvidence(requiredness, 3, null);
    }

    [Test]
    public async Task Optional_geopoint_missing_values_pass_logical_type_validation()
    {
        var service = new DatasetValidationService(new ResourceReaderFactory(
            new CsvStream("location\r\n" + Cell("MISSING") + Cell("4.35,50.85"))));
        var report = await service.ValidateAsync(Contract("default", required: false), DatasetValidationChecks.Constraint);

        Assert.That(Finding(report, "logicalType").Outcome, Is.EqualTo(RuleOutcome.Passed));
        Assert.That(report.Results.Any(result => result.Descriptor.ExecutionId.EndsWith(":required", StringComparison.Ordinal)), Is.False);
    }

    private static RuleResult Finding(RuleEvaluationReport report, string check)
        => report.Results.Single(result => result.Descriptor.ExecutionId.EndsWith($":location:{check}", StringComparison.Ordinal));

    private static void AssertEvidence(RuleResult result, long record, string? observed)
    {
        var evidence = (Dictionary<string, object?>)result.Measurement.Evidence.Single().Value.ToObject()!;
        Assert.That(evidence["file"], Is.EqualTo("places.csv"));
        Assert.That(evidence["record"], Is.EqualTo(record));
        Assert.That(evidence["observed"], Is.EqualTo(new[] { observed }));
    }

    private static string Cell(string value) => "\"" + value.Replace("\"", "\"\"") + "\"\r\n";

    private static DataContract Contract(string format, bool required)
    {
        var json = $$$"""
            {"name":"places","resources":[{"name":"places","path":"places.csv",
              "schema":{"missingValues":["MISSING"],"fields":[
                {"name":"location","type":"geopoint","format":"{{{format}}}",
                 "constraints":{"required":{{{(required ? "true" : "false")}}}}}
              ]}}]}
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return new DataPackageFactory().LoadFromStream(stream).ToCanonicalContract().RequireValue();
    }

    private sealed class CsvStream(string content) : IEndpointStreamResolver
    {
        public ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(content)));
    }
}
