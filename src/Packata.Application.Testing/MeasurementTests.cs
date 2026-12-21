using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Measurements;

namespace Packata.Application.Testing;

public sealed class MeasurementTests
{
    [TestCase("kW", "MW", 1500, 1.5)]
    [TestCase("Cel", "K", 25, 298.15)]
    [TestCase("[degF]", "Cel", 32, 0)]
    [TestCase("km/h", "m/s", 100, 27.77777777777778)]
    [TestCase("%", "1", 50, 0.5)]
    [TestCase("MW", "MW", 1500, 1500)]
    [TestCase("[ft_i]", "m", 1, 0.3048)]
    [TestCase("[yd_i]", "m", 1, 0.9144)]
    [TestCase("[mi_i]", "m", 1, 1609.344)]
    [TestCase("[lb_av]", "kg", 1, 0.45359237)]
    public void ConvertsUcumUnits(string source, string target, double input, double expected)
    {
        var plan = UcumMeasurementService.Bind(source, target);
        Assert.That(plan.Convert(input), Is.EqualTo(expected).Within(1e-10));
        Assert.That(UcumMeasurementService.Bind(target, source).Convert(expected), Is.EqualTo(input).Within(1e-9));
    }

    [TestCase("kg", "m")]
    [TestCase("m", "m2")]
    [TestCase("g.m", "g.s")]
    public void RejectsIncompatibleDimensions(string source, string target) =>
        Assert.Throws<IncompatibleUnitException>(() => UcumMeasurementService.Bind(source, target));

    [TestCase("KW", "MW")]
    [TestCase("B[W]", "W")]
    [TestCase("m/(s.s)", "m/s2")]
    public void RejectsUnsupportedConversions(string source, string target) =>
        Assert.Catch<ArgumentException>(() => UcumMeasurementService.Bind(source, target));

    [Test]
    public void TemperatureDifferenceUsesScaleWithoutAbsoluteOffset()
    {
        const string difference = "http://qudt.org/vocab/quantitykind/TemperatureDifference";
        var source = new MeasurementDescriptor("[degF]", QuantityKind: difference);
        var target = new MeasurementDescriptor("Cel", QuantityKind: difference);
        Assert.That(UcumMeasurementService.Bind(source, target).Convert(18m), Is.EqualTo(10m).Within(0.00000000000000000000000001m));
        Assert.That(() => UcumMeasurementService.Bind(source, new MeasurementDescriptor("Cel")), Throws.ArgumentException);
    }
    [Test]
    public void QudtMeasurementRecognizesTorque()
    {
        var diagnostics = new List<MappingDiagnostic>();
        var descriptor = MeasurementValidation.Read("number", "N.m", "http://qudt.org/vocab/unit/N-M",
            "http://qudt.org/vocab/quantitykind/Torque", "torque", diagnostics);
        Assert.That(descriptor?.Unit, Is.EqualTo("N.m"));
        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public void MapsVendorQualifiedOdcsMeasurementAndRespectsOverride()
    {
        var document = ContractDocument.Parse("""
            apiVersion: v3.2.0
            kind: DataContract
            id: measurements
            version: 1.0.0
            schema:
              - name: readings
                properties:
                  - name: reading
                    logicalType: number
                    customProperties:
                      - {vendor: packata, property: unit, value: kW}
                      - {vendor: acme, property: unit, value: MW}
            """);
        Assert.That(document.Map().RequireValue().Assets[0].Schema!.Fields[0].Measurement?.Unit, Is.EqualTo("kW"));
        var options = document.MappingOptions;
        document = document with { MappingOptions = options with { Odcs = options.Odcs with
            { Field = options.Odcs.Field with { Unit = Packata.OpenDataContract.Mapping.OdcsBindingOverride.ForVendor("acme") } } } };
        Assert.That(document.Map().RequireValue().Assets[0].Schema!.Fields[0].Measurement?.Unit, Is.EqualTo("MW"));
        var native = (Packata.OpenDataContract.DataContract)document.NativeDocument;
        Assert.That(native.Schema[0].Properties[0].CustomProperties.Select(property => property.Vendor), Is.EqualTo(new[] { "packata", "acme" }));
    }

    [Test]
    public void MapsDataPackageMeasurementAndProjectsCanonicalMetadataToOdcs()
    {
        var document = ContractDocument.Parse("""
            {"name":"measurements","resources":[{"name":"readings","path":"readings.csv","schema":{"fields":[
                {"name":"reading","type":"number","packata:unit":"N.m","packata:unitReference":"http://qudt.org/vocab/unit/N-M","packata:quantityKind":"http://qudt.org/vocab/quantitykind/Torque"}
            ]}}]}
            """);
        var mapping = document.Map();
        Assert.That(mapping.IsSuccessful, Is.True, string.Join("\n", mapping.Diagnostics));
        var measurement = mapping.RequireValue().Assets[0].Schema!.Fields[0].Measurement;
        Assert.That(measurement, Is.EqualTo(new MeasurementDescriptor("N.m", "http://qudt.org/vocab/unit/N-M", "http://qudt.org/vocab/quantitykind/Torque")));
        var properties = Packata.OpenDataContract.Mapping.CanonicalMappingExtensions.ToOdcsMeasurementProperties(measurement);
        Assert.That(properties.Select(property => property.Vendor), Is.All.EqualTo("packata"));
        Assert.That(properties.Select(property => property.Property), Is.EqualTo(new[] { "unit", "unitReference", "quantityKind" }));
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(document.NativeDocument, new Newtonsoft.Json.JsonSerializerSettings
        {
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
            NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore,
        });
        Assert.That(ContractDocument.Parse(json).Map().RequireValue().Assets[0].Schema!.Fields[0].Measurement, Is.EqualTo(measurement));
    }

    [TestCase("km", "http://qudt.org/vocab/unit/M", MappingSeverity.Error, "MEASUREMENT_EQUIVALENCE")]
    [TestCase("kg", "http://qudt.org/vocab/unit/M", MappingSeverity.Error, "MEASUREMENT_EQUIVALENCE")]
    [TestCase("Cel", "http://qudt.org/vocab/unit/K", MappingSeverity.Error, "MEASUREMENT_EQUIVALENCE")]
    [TestCase(null, "http://qudt.org/vocab/unit/does-not-exist", MappingSeverity.Warning, "MEASUREMENT_UNRESOLVED")]
    [TestCase(null, "https://example.org/unit/meter", MappingSeverity.Warning, "MEASUREMENT_UNRESOLVED")]
    public void ReportsMeasurementDiagnostics(string? unit, string reference, MappingSeverity severity, string code)
    {
        var diagnostics = new List<MappingDiagnostic>();
        var declaration = MeasurementValidation.Read("number", unit, reference, null, "field", diagnostics);
        Assert.That(declaration?.UnitReference, Is.EqualTo(reference));
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Code == code && diagnostic.Severity == severity), Is.True);
    }

    [Test]
    public void SelectsOfflineVocabularySnapshotExplicitly()
    {
        var reference = "http://qudt.org/vocab/unit/example";
        var diagnostics = new List<MappingDiagnostic>();
        var known = new MeasurementVocabulary("fixture-1", new StringReader("example\t\t\t\n"), new StringReader(""));
        var unknown = new MeasurementVocabulary("fixture-2", new StringReader(""), new StringReader(""));
        Assert.That(MeasurementValidation.Read("number", null, reference, null, "field", diagnostics, known)?.UnitReference, Is.EqualTo(reference));
        Assert.That(diagnostics, Is.Empty);
        Assert.That(MeasurementValidation.Read("number", null, reference, null, "field", diagnostics, unknown)?.UnitReference, Is.EqualTo(reference));
        Assert.That(diagnostics.Single().Message, Does.Contain("fixture-2"));
    }
    [Test]
    public async Task ProjectsLocalPropertyByStableId()
    {
        var document = ContractDocument.Parse("""
            apiVersion: v3.2.0
            kind: DataContract
            id: local-conversion
            version: 1.0.0
            servers:
              - {server: source, type: local, path: './', format: csv}
            schema:
              - name: input
                id: measurements
                physicalName: readings.csv
                properties:
                  - name: inputPower
                    id: activePower
                    logicalType: number
                    customProperties: [{vendor: packata, property: unit, value: kW}]
                  - {name: marker, logicalType: string}
              - name: output
                properties:
                  - name: power
                    logicalType: number
                    customProperties: [{vendor: packata, property: unit, value: MW}]
                    transformSourceObjects: ['#/schema/measurements/properties/activePower']
                    transformLogic: ucum::unit-conversion
                  - name: watts
                    logicalType: number
                    customProperties: [{vendor: packata, property: unit, value: W}]
                    transformSourceObjects: ['#/schema/measurements/properties/activePower']
                    transformLogic: ucum::unit-conversion
            """);
        var mapping = document.Map();
        Assert.That(mapping.IsSuccessful, Is.True, string.Join("\n", mapping.Diagnostics));
        var contract = mapping.RequireValue();
        var request = DataPreviewService.SelectRequest(contract, contract.Assets[1]);
        request = request with { Endpoint = request.Endpoint with { Format = new("csv", Options: new Dictionary<string, object?>
            { ["delimiter"] = ",", ["header"] = true, ["lineTerminator"] = "\n" }) } };
        var streams = new CsvStreams();
        using var reader = await new Packata.ResourceReaders.ResourceReaderFactory(streams).OpenAsync(request);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetDecimal(0), Is.EqualTo(1.5m));
        Assert.That(reader.GetDecimal(1), Is.EqualTo(1500000m));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.IsDBNull(0), Is.True);
        Assert.That(reader.IsDBNull(1), Is.True);
        Assert.That(reader.Read(), Is.False);
        Assert.That(streams.Opened, Is.EqualTo(1));
    }

    [TestCase("[]", "ucum::unit-conversion", "exactly one")]
    [TestCase("['#/schema/source/properties/power', '#/schema/source/properties/power']", "ucum::unit-conversion", "exactly one")]
    [TestCase("['#/schema/source']", "ucum::unit-conversion", "stable-property-id")]
    [TestCase("['#/schema/source/properties/unknown']", "ucum::unit-conversion", "unresolved")]
    [TestCase("['#/schema/target/properties/result']", "ucum::unit-conversion", "computed")]
    [TestCase("['#/schema/source/properties/power']", "unit-conversion(power)", "Unsupported unit conversion syntax")]
    public void ReportsLocalBindingFailures(string references, string operation, string message)
    {
        var document = ContractDocument.Parse($$"""
            apiVersion: v3.2.0
            kind: DataContract
            id: local-conversion
            version: 1.0.0
            servers:
              - {server: source, type: local, path: readings.csv, format: csv}
            schema:
              - name: input
                id: source
                properties:
                  - name: inputPower
                    id: power
                    logicalType: number
                    customProperties: [{vendor: packata, property: unit, value: kW}]
              - name: output
                id: target
                properties:
                  - name: power
                    id: result
                    logicalType: number
                    customProperties: [{vendor: packata, property: unit, value: MW}]
                    transformSourceObjects: {{references}}
                    transformLogic: '{{operation}}'
            """);
        var contract = document.Map().RequireValue();
        Assert.That(() => DataPreviewService.SelectRequest(contract, contract.Assets[1]),
            Throws.TypeOf<DataPreviewSelectionException>().With.Message.Contains(message));
    }
    [Test]
    public void MeasurementMetadataAloneDoesNotCreateConversion()
    {
        var document = ContractDocument.Parse("""
            apiVersion: v3.2.0
            kind: DataContract
            id: local-measurement
            version: 1.0.0
            servers:
              - {server: source, type: local, path: readings.csv, format: csv}
            schema:
              - name: input
                properties:
                  - name: power
                    logicalType: number
                    customProperties: [{vendor: packata, property: unit, value: kW}]
            """);
        var contract = document.Map().RequireValue();
        Assert.That(DataPreviewService.SelectRequest(contract, contract.Assets[0]).DerivedCsv, Is.Null);
    }
    private sealed class CsvStreams : Packata.Core.Reading.IEndpointStreamResolver
    {
        internal int Opened { get; private set; }
        public ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default)
        {
            Opened++;
            return ValueTask.FromResult<Stream>(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("inputPower,marker\n1500,a\n,b\n")));
        }
    }
}
