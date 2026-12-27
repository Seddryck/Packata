using System.Text;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.OpenDataContract;
using Packata.OpenDataContract.Mapping;
using Packata.ResourceReaders;
using DataContract = Packata.Core.Contracts.DataContract;

namespace Packata.Application.Testing;

public sealed class ExpressifCsvProjectionTests
{
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    public async Task ReadsDemoTsShapeFromTheSourceBinding(bool header, bool multiplePartitions)
    {
        var (contract, output) = Load();
        var request = DataPreviewService.SelectRequest(contract, output);
        Assert.That(request.Endpoint.Id, Is.EqualTo("local_csv/sensor_readings"));
        request = WithDialect(request, header);
        if (multiplePartitions)
        {
            var source = (PathLocation)request.Endpoint.Location;
            request = request with { Endpoint = request.Endpoint with { Location = source with
                { Paths = [source.Paths[0], "data/readings/month=2025-02/readings-feb.csv"] } } };
        }
        var input = header
            ? "site_id;temperature_c;sample_time;sample_date\nSITE01;13.23;14:30:45;2025-01-01\nSITE02;14.75;01:02:03;2025-02-01\n"
            : "2025-01-01;14:30:45;13.23;SITE01\n2025-02-01;01:02:03;14.75;SITE02\n";
        var streams = new CsvStreams(input);
        using var reader = await new ResourceReaderFactory(streams).OpenAsync(request);
        Assert.That(reader.Read(), Is.True);
        Assert.That(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName),
            Is.EqualTo(new[] { "Timestamp", "Value", "site_id" }));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(DateTime)));
        Assert.That(reader.GetFieldType(1), Is.EqualTo(typeof(decimal)));
        Assert.That(reader.GetDateTime(0), Is.EqualTo(new DateTime(2025, 1, 1, 14, 30, 45)));
        Assert.That(reader.GetDateTime(0).Kind, Is.EqualTo(DateTimeKind.Unspecified));
        Assert.That(reader.GetDecimal(1), Is.EqualTo(13.23m));
        Assert.That(reader.GetString(2), Is.EqualTo("SITE01"));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetDateTime(0), Is.EqualTo(new DateTime(2025, 2, 1, 1, 2, 3)));
        Assert.That(reader.GetDecimal(1), Is.EqualTo(14.75m));
        if (multiplePartitions)
        {
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetDecimal(1), Is.EqualTo(13.23m));
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetDecimal(1), Is.EqualTo(14.75m));
        }
        Assert.That(reader.Read(), Is.False);
        var paths = multiplePartitions ? new[] { "readings.csv", "readings-feb.csv" } : ["readings.csv"];
        Assert.That(streams.Paths.Select(Path.GetFileName), Is.EqualTo(paths));
    }

    [TestCase(".absent", "unresolved", false)]
    [TestCase(".sample_date", "ambiguous", true)]
    [TestCase("@observationTime", "external variables", false)]
    [TestCase(".sample_date.year", "static top-level field references", false)]
    [TestCase(".sample_date | no-such-function()", "Invalid Expressif expression", false)]
    [TestCase("", "Invalid Expressif expression", false)]
    public async Task ReportsExpressionSetupErrors(string expression, string diagnostic, bool duplicate)
    {
        var (contract, output) = Load(expression);
        var request = DataPreviewService.SelectRequest(contract, output);
        if (duplicate)
        {
            var schema = request.DerivedCsv!.SourceSchema;
            request = request with { DerivedCsv = request.DerivedCsv with { SourceSchema = schema with { Fields = [..schema.Fields, schema.Fields[0]] } } };
        }
        var error = await Assert.ThrowsAsync<CsvProjectionException>(async () =>
        {
            using var reader = await new ResourceReaderFactory(new CsvStreams("")).OpenAsync(request);
        });
        Assert.That(error!.Message, Does.Contain("temperature_projection").And.Contain("Timestamp").And.Contain(diagnostic));
    }

    [Test]
    public async Task ReportsAnIncompatibleResultWhenAccessingTheRow()
    {
        var (contract, output) = Load(".temperature_c");
        var request = WithDialect(DataPreviewService.SelectRequest(contract, output), header: true);
        using var reader = await new ResourceReaderFactory(new CsvStreams(
            "sample_date;sample_time;temperature_c;site_id\n2025-01-01;14:30:45;13.23;SITE01\n")).OpenAsync(request);
        Assert.That(reader.Read(), Is.True);
        var error = Assert.Throws<CsvProjectionException>(() => reader.GetValue(0));
        Assert.That(error!.Message, Does.Contain("temperature_projection").And.Contain("Timestamp").And.Contain("DateTime").And.Contain("Decimal"));
    }

    [Test]
    public async Task UntaggedTransformStillReadsItsOwnPhysicalColumn()
    {
        var (contract, _) = Load();
        var asset = contract.Assets[0];
        var request = WithDialect(DataPreviewService.SelectRequest(contract, asset), header: true);
        Assert.That(request.DerivedCsv, Is.Null);
        using var reader = await new ResourceReaderFactory(new CsvStreams(
            "sample_date;sample_time;temperature_c;site_id\n2025-01-01;14:30:45;13.23;SITE01\n")).OpenAsync(request);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetDecimal(2), Is.EqualTo(13.23m));
    }

    private static DataEndpointReadRequest WithDialect(DataEndpointReadRequest request, bool header)
        => request with { Endpoint = request.Endpoint with { Format = new("csv", Options: new Dictionary<string, object?>
            { ["delimiter"] = ";", ["header"] = header, ["lineTerminator"] = "\n" }) } };

    private static (DataContract Contract, DataAsset Output) Load(
        string timestamp = ".sample_date | text-to-datetime(\"yyyy-MM-dd\") | set-time(.sample_time)")
    {
        using var yaml = new MemoryStream(Encoding.UTF8.GetBytes($$"""
            apiVersion: v3.2.0
            kind: DataContract
            id: sensor-timeseries
            name: sensor_timeseries
            version: '1.0.0'
            status: draft
            servers:
              - server: local_csv
                type: local
                path: './data/'
                format: csv
            schema:
              - name: sensor_readings
                physicalName: readings/month=2025-01/readings.csv
                properties:
                  - name: sample_date
                    logicalType: date
                  - name: sample_time
                    logicalType: time
                  - name: temperature_c
                    logicalType: number
                    transformLogic: historical_temperature / 100
                  - name: site_id
                    logicalType: string
              - name: temperature_projection
                properties:
                  - name: Timestamp
                    logicalType: timestamp
                    transformSourceObjects: [sensor_readings]
                    transformLogic: >-
                      expressif::
                      {{timestamp}}
                  - name: Value
                    logicalType: number
                    transformSourceObjects: [sensor_readings]
                    transformLogic: 'expressif:: .temperature_c'
                  - name: site_id
                    logicalType: string
            """));
        var mapped = new OpenDataContractMapper().Map(new DataContractFactory().LoadFromStream(yaml));
        Assert.That(mapped.IsSuccessful, Is.True, string.Join("\n", mapped.Diagnostics));
        var contract = mapped.RequireValue();
        return (contract, contract.Assets[1]);
    }

    private sealed class CsvStreams(string csv) : IEndpointStreamResolver
    {
        internal List<string> Paths { get; } = [];

        public ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default)
        {
            Paths.Add(path);
            return ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(csv)));
        }
    }
}
