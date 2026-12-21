using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public class DataValidateCommandTests
{
    private const string Odcs = """
        apiVersion: v3.2.0
        kind: DataContract
        id: orders
        version: 1.0.0
        status: active
        servers:
          - server: local
            type: local
            format: csv
            path: orders.csv
            customProperties:
              - vendor: packata
                property: lineTerminator
                value: "\n"
        schema:
          - name: orders
            physicalType: table
            properties:
              - name: id
                logicalType: integer
              - name: name
                logicalType: string
        """;

    [TestCase("", true, true, 1)]
    [TestCase("--structure", true, false, 0)]
    [TestCase("--constraint", false, true, 1)]
    [TestCase("--constraint --structure", true, true, 1)]
    public async Task Flags_select_checks_for_the_same_bound_data(string flags, bool structure, bool constraint, int exitCode)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Odcs);
        workspace.Write("orders.csv", "id,name\ntwo,Alice\n2.50,Bob\n2.00,Chloe\n3,Dana\n");
        var result = await CliWorkspace.Run(["data", "validate", source, "--output-format", "json", .. flags.Split(' ', StringSplitOptions.RemoveEmptyEntries)]);
        Assert.That(result.ExitCode, Is.EqualTo(exitCode), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        var results = report["results"]!;
        Assert.Multiple(() =>
        {
            Assert.That(results.Any(check => Backend(check) == "packata.structure"), Is.EqualTo(structure));
            Assert.That(results.Any(check => Backend(check) == "packata.constraint"), Is.EqualTo(constraint));
            Assert.That((bool?)report["passed"], Is.EqualTo(!constraint));
            if (constraint)
            {
                var integer = Check(report, ":id:logicalType");
                Assert.That((string?)integer["outcome"], Is.EqualTo("Failed"));
                Assert.That((long?)integer["measurement"]!["population"], Is.EqualTo(4));
                Assert.That(integer["measurement"]!["evidence"]!.Count(), Is.EqualTo(3));
            }
        });
    }

    [TestCase("--structure", 0)]
    [TestCase("--constraint", 1)]
    [TestCase("", 1)]
    public async Task Spatial_subtype_validation_reports_actual_geometry_and_row_evidence(string mode, int exit)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("config.json", """{"mapping.odcs.enableSpatialRfc0048":"true"}""");
        var source = workspace.Write("contract.yaml", Odcs.Replace("        logicalType: string", """
                    logicalType: geometry
                    nullable: true
                    logicalTypeOptions: {crs: 'EPSG:28992', subType: [Polygon, MultiPolygon], dimensions: XY, encoding: wkt}
            """));
        workspace.Write("orders.csv", "id,name\n1,\"POLYGON ((0 0,1 0,1 1,0 0))\"\n2,\"MULTIPOLYGON (((0 0,1 0,1 1,0 0)))\"\n"
            + "3,POINT (0 0)\n4,\"LINESTRING (0 0,1 1)\"\n5,GEOMETRYCOLLECTION EMPTY\n6\n");
        string[] args = ["data", "validate", source, .. mode.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        var environment = new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path };
        var result = await CliWorkspace.RunWithEnvironment(environment, [.. args, "--output-format", "json"]);
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        if (mode == "--structure")
        {
            Assert.That(report["results"]!.All(check => Backend(check) == "packata.structure"), Is.True);
            return;
        }

        var measurement = Check(report, ":name:spatial-subtype")["measurement"]!;
        var evidence = measurement["evidence"]!.Select(item => item["value"]!["value"]!).ToArray();
        Assert.That(evidence.Select(item => (long?)item.SelectToken("record.value.value")), Is.EqualTo(new long[] { 3, 4, 5 }), result.Output);
        Assert.That(evidence.Select(item => (string?)item.SelectToken("observed.value[0].value.value")), Is.EqualTo(new[] { "Point", "LineString", "GeometryCollection" }));
        Assert.That(evidence.Select(item => (string?)item.SelectToken("expected.value.value")), Is.All.EqualTo("Polygon, MultiPolygon"));
        var plain = await CliWorkspace.RunWithEnvironment(environment, args);
        Assert.That(plain.Output, Does.Contain("Violating rows: 3 of 6").And.Contain("Polygon, MultiPolygon"));
    }

    [TestCase(true, "subType: Point, encoding: wkt", "POINT (0 0)", 0, "spatial-subtype")]
    [TestCase(true, "subType: [Point], encoding: wkt", "POINT (0 0)", 0, "spatial-subtype")]
    [TestCase(true, "encoding: wkt", "GEOMETRYCOLLECTION EMPTY", 0, "spatial-value")]
    [TestCase(true, "subType: Point, encoding: wkt", "POINT broken", 1, "invalid spatial value")]
    [TestCase(true, "subType: Point", "POINT (0 0)", 4, "SPATIAL_ENCODING_OR_REPRESENTATION_UNSUPPORTED")]
    [TestCase(false, "subType: Point, encoding: wkt", "POINT (0 0)", 1, "Unsupported logical type")]
    public async Task Spatial_constraints_respect_opt_in_and_distinguish_malformed_from_unsupported(
        bool profile, string options, string value, int exit, string expected)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("config.json", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["mapping.odcs.enableSpatialRfc0048"] = profile.ToString()
        }));
        var source = workspace.Write("contract.yaml", Odcs.Replace("        logicalType: string",
            $"        logicalType: geometry\n        logicalTypeOptions: {{crs: 'EPSG:28992', {options}}}"));
        workspace.Write("orders.csv", $"id,name\n1,{value}\n");
        var result = await CliWorkspace.RunWithEnvironment(new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path },
            "data", "validate", source, "--constraint");
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        Assert.That(result.Output + result.Error, Does.Contain(expected));
    }

    [TestCase("parquet")]
    [TestCase("hex")]
    [TestCase("base64")]
    public async Task Spatial_wkb_constraints_produce_the_same_result_for_delimited_and_parquet_sources(string sourceFormat)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("config.json", """{"mapping.odcs.enableSpatialRfc0048":"true"}""");
        var wkt = new NetTopologySuite.IO.WKTReader();
        var wkb = new NetTopologySuite.IO.WKBWriter();
        var values = new[] { wkb.Write(wkt.Read("POLYGON ((0 0,1 0,1 1,0 0))")), wkb.Write(wkt.Read("POINT (0 0)")) };
        var contract = Odcs.Replace("        logicalType: string",
            "        logicalType: geometry\n        logicalTypeOptions: {crs: 'EPSG:28992', subType: Polygon, dimensions: XY, encoding: wkb}");
        if (sourceFormat == "parquet")
        {
            contract = contract.Replace("orders.csv", "orders.parquet").Replace("format: csv", "format: parquet");
            await using var stream = File.Create(Path.Combine(workspace.Path, "orders.parquet"));
            var id = new Parquet.Schema.DataField<int>("id");
            var geometry = new Parquet.Schema.DataField<byte[]>("name");
            await using var writer = await Parquet.ParquetWriter.CreateAsync(new Parquet.Schema.ParquetSchema(id, geometry), stream);
            using var group = writer.CreateRowGroup();
            await group.WriteAsync<int>(id, new[] { 1, 2 }.AsMemory());
            await group.WriteAsync(geometry, values);
        }
        else
        {
            if (sourceFormat == "base64")
            {
                contract = contract.Replace("dimensions: XY, encoding: wkb}",
                    "dimensions: XY, encoding: wkb}\n        customProperties: [{vendor: packata, property: wkbTransport, value: base64}]");
            }

            var cells = sourceFormat == "base64" ? values.Select(bytes => Convert.ToBase64String(bytes)) : values.Select(Convert.ToHexString);
            var rows = cells.Select((cell, index) => $"{index + 1},{cell}\n");
            workspace.Write("orders.csv", "id,name\n" + string.Concat(rows));
        }
        var source = workspace.Write("contract.yaml", contract);
        var result = await CliWorkspace.RunWithEnvironment(new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path },
            "data", "validate", source, "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That((string?)Check(report, ":name:spatial-subtype")["outcome"], Is.EqualTo("Failed"));
        Assert.That((long?)Check(report, ":name:spatial-subtype").SelectToken("measurement.value.value.value"), Is.EqualTo(1L));
    }

    [Test]
    public async Task Spatial_contract_validation_does_not_open_the_dataset()
    {
        using var workspace = new CliWorkspace();
        var (source, environment) = SpatialContract(workspace, "wkt", nullable: null);
        var result = await CliWorkspace.RunWithEnvironment(environment, "contract", "validate", source);
        Assert.That(result.ExitCode, Is.Zero, result.Error + result.Output);
    }

    [TestCase(true, 0, "Passed")]
    [TestCase(false, 1, "Failed")]
    public async Task Missing_spatial_cells_follow_nullability_without_failing_subtype(bool nullable, int exit, string outcome)
    {
        using var workspace = new CliWorkspace();
        var (source, environment) = SpatialContract(workspace, "wkt", nullable);
        workspace.Write("orders.csv", "id,name\n1,POINT (0 0)\n2\n");
        var result = await CliWorkspace.RunWithEnvironment(environment, "data", "validate", source, "--constraint", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That((string?)Check(report, ":name:spatial-subtype")["outcome"], Is.EqualTo("Passed"));
        var required = report["results"]!.SingleOrDefault(item =>
            ((string?)item["descriptor"]?["executionId"])?.EndsWith(":name:required", StringComparison.Ordinal) == true);
        if (nullable) Assert.That(required, Is.Null);
        else Assert.That((string?)required?["outcome"], Is.EqualTo(outcome));
    }

    [TestCase("wkt", "POINT (0 0)", "POLYGON EMPTY", "POINT broken")]
    [TestCase("geojson", """{"type":"Point","coordinates":[0,0]}""", """{"type":"Polygon","coordinates":[]}""", "{broken}")]
    public async Task Spatial_geometry_failures_keep_distinct_row_diagnostics(string encoding, string valid, string disallowed, string malformed)
    {
        using var workspace = new CliWorkspace();
        var (source, environment) = SpatialContract(workspace, encoding, nullable: true);
        workspace.Write("orders.csv", $"id,name\n1,{CsvCell(valid)}\n2,{CsvCell(disallowed)}\n3,{CsvCell(malformed)}\n4,{CsvCell(valid)}\n");
        var result = await CliWorkspace.RunWithEnvironment(environment, "data", "validate", source, "--constraint", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        var measurement = Check(JObject.Parse(result.Output), ":name:spatial-subtype")["measurement"]!;
        Assert.That((long?)measurement["population"], Is.EqualTo(4));
        var evidence = measurement["evidence"]!.Select(item => item["value"]!["value"]!).ToArray();
        Assert.That(evidence.Select(item => (long?)item.SelectToken("record.value.value")), Is.EqualTo(new long[] { 2, 3 }));
        Assert.That(evidence.Select(item => (string?)item.SelectToken("code.value.value")),
            Is.EqualTo(new[] { "SPATIAL_SUBTYPE_MISMATCH", "SPATIAL_VALUE_INVALID" }));
    }

    [TestCase("POINT (4 50)", 0, "Passed")]
    [TestCase("POINT (100 40)", 1, "Failed")]
    public async Task Spatial_extent_is_checked_during_dataset_validation(string point, int exit, string outcome)
    {
        using var workspace = new CliWorkspace();
        var (source, environment) = SpatialContract(workspace, "wkt", nullable: null);
        var contract = File.ReadAllText(source).Replace("    properties:",
            "    spatialExtent: {bbox: [2.5, 49.5, 6.4, 51.6]}\n    properties:", StringComparison.Ordinal);
        workspace.Write("contract.yaml", contract);
        workspace.Write("orders.csv", $"id,name\n1,{point}\n");
        var result = await CliWorkspace.RunWithEnvironment(environment, "data", "validate", source, "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var check = Check(JObject.Parse(result.Output), ":name:spatial-subtype");
        Assert.That((string?)check["outcome"], Is.EqualTo(outcome));
        if (exit != 0)
            Assert.That((string?)check.SelectToken("measurement.evidence[0].value.value.code.value.value"), Is.EqualTo("SPATIAL_EXTENT_VIOLATION"));
    }

    private static string CsvCell(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static (string Source, Dictionary<string, string?> Environment) SpatialContract(CliWorkspace workspace, string encoding, bool? nullable)
    {
        workspace.Write("config.json", """{"mapping.odcs.enableSpatialRfc0048":"true"}""");
        var nullability = nullable is { } flag ? $"        nullable: {flag.ToString().ToLowerInvariant()}\n" : "";
        var source = workspace.Write("contract.yaml", Odcs.Replace("        logicalType: string",
            "        logicalType: geometry\n" + nullability
            + $"        logicalTypeOptions: {{crs: 'OGC:CRS84', subType: Point, dimensions: XY, encoding: {encoding}}}"));
        return (source, new() { ["PACKATA_CONFIG_HOME"] = workspace.Path });
    }

    [TestCase("name\nAlice\n", 4, "Inconclusive", "CONSTRAINT_COLUMN_UNAVAILABLE")]
    [TestCase("id,name\n,Alice\n", 1, "Failed", null)]
    [TestCase("id,name\ntwo,Alice\n", 1, "Failed", null)]
    public async Task Constraint_only_distinguishes_missing_column_from_invalid_or_missing_cell(string csv, int exit, string outcome, string? diagnostic)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Odcs.Replace("        logicalType: integer", "        logicalType: integer\n        required: true"));
        workspace.Write("orders.csv", csv);
        var result = await CliWorkspace.Run("data", "validate", source, "--constraint", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        var required = Check(report, ":id:required");
        Assert.Multiple(() =>
        {
            Assert.That((string?)required["outcome"], Is.EqualTo(outcome));
            Assert.That((string?)Check(report, ":id:logicalType")["outcome"], Is.EqualTo(outcome));
            Assert.That(report["results"]!.All(check => Backend(check) == "packata.constraint"), Is.True);
            if (diagnostic is not null) Assert.That(result.Output, Does.Contain(diagnostic));
        });
    }

    [TestCase("id\n42\n", 0, "Passed", "Passed")]
    [TestCase("id\n1\n", 1, "Passed", "Failed")]
    [TestCase("other\n1\n", 4, "Failed", "Inconclusive")]
    [TestCase(null, 3, "Error", "Inconclusive")]
    public async Task Combined_validation_distinguishes_missing_target_column_from_an_orphan(string? customers, int exit, string structure, string constraint)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("package.json", """
            {"name":"shop","resources":[
              {"name":"orders","path":"orders.csv","format":"csv","dialect":{"header":true,"lineTerminator":"\n"},
               "schema":{"fields":[{"name":"customer_id","type":"integer"}],"foreignKeys":[{"fields":["customer_id"],"reference":{"resource":"customers","fields":["id"]}}]}},
              {"name":"customers","path":"customers.csv","format":"csv","dialect":{"header":true,"lineTerminator":"\n"},
               "schema":{"fields":[{"name":"id","type":"integer"}]}}
            ]}
            """);
        workspace.Write("orders.csv", "customer_id\n42\n");
        if (customers is not null) workspace.Write("customers.csv", customers);
        var result = await CliWorkspace.Run("data", "validate", source, "--asset", "orders", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.Multiple(() =>
        {
            Assert.That((string?)Check(report, ":relationship:0:")["outcome"], Is.EqualTo(structure));
            Assert.That((string?)Check(report, ":foreignKey:0")["outcome"], Is.EqualTo(constraint));
        });
    }

    [Test]
    public async Task DataPackage_value_requiredness_is_independent_of_fields_match()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("package.json", """
            {"name":"sample","resources":[{"name":"orders","path":"orders.csv","format":"csv",
            "dialect":{"header":true,"lineTerminator":"\n"},"schema":{"fieldsMatch":"superset","missingValues":["-"],
            "fields":[{"name":"id","type":"integer","constraints":{"required":true}},{"name":"note","type":"string"}]}}]}
            """);
        workspace.Write("orders.csv", "id,note\n-,\n");
        var result = await CliWorkspace.Run("data", "validate", source, "--constraint", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.Multiple(() =>
        {
            Assert.That((string?)Check(report, ":id:logicalType")["outcome"], Is.EqualTo("Passed"));
            Assert.That((string?)Check(report, ":id:required")["outcome"], Is.EqualTo("Failed"));
            Assert.That((string?)Check(report, ":note:logicalType")["outcome"], Is.EqualTo("Passed"));
        });
    }

    [TestCase("label,id\nAlice,1\nBob\n", 1, "Passed", "Failed")]
    [TestCase("label,id\nAlice,1\nBob,\"3\n", 3, "Error", "Error")]
    public async Task Raw_reader_distinguishes_short_records_from_malformed_csv(string csv, int exit, string type, string required)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("package.json", """
            {"name":"sample","resources":[{"name":"orders","path":"orders.csv","format":"csv","dialect":{"header":true,"lineTerminator":"\n"},
            "schema":{"fields":[{"name":"label","type":"string"},{"name":"id","type":"integer","constraints":{"required":true}}]}}]}
            """);
        workspace.Write("orders.csv", csv);
        var result = await CliWorkspace.Run("data", "validate", source, "--constraint", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.Multiple(() =>
        {
            Assert.That((string?)Check(report, ":id:logicalType")["outcome"], Is.EqualTo(type));
            Assert.That((string?)Check(report, ":id:required")["outcome"], Is.EqualTo(required));
        });
    }

    [Test]
    public async Task Default_validation_checks_native_parquet_values()
    {
        using var workspace = new CliWorkspace();
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "iris.parquet"), Path.Combine(workspace.Path, "iris.parquet"));
        var source = workspace.Write("package.json", """
            {"name":"iris","resources":[{"name":"flowers","path":"iris.parquet","format":"parquet",
            "schema":{"fieldsMatch":"partial","fields":[{"name":"Sepal.Length","type":"number","constraints":{"minimum":5}}]}}]}
            """);
        var result = await CliWorkspace.Run("data", "validate", source, "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.Multiple(() =>
        {
            Assert.That((string?)Check(report, ":schemaType:Sepal.Length")["outcome"], Is.EqualTo("Passed"));
            Assert.That((string?)Check(report, ":Sepal.Length:logicalType")["outcome"], Is.EqualTo("Passed"));
            Assert.That((string?)Check(report, ":Sepal.Length:minimum:0")["outcome"], Is.EqualTo("Failed"));
        });
    }

    [TestCase("id,name\n", 0, "Passed", "Passed")]
    [TestCase("id,name,name\n2,Alice,Al\n", 4, "Passed", "Inconclusive")]
    public async Task Raw_binding_uses_observed_headers_for_empty_inputs_and_ambiguous_fields(string csv, int exit, string id, string name)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Odcs);
        workspace.Write("orders.csv", csv);
        var result = await CliWorkspace.Run("data", "validate", source, "--constraint", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.Multiple(() =>
        {
            Assert.That((string?)Check(report, ":id:logicalType")["outcome"], Is.EqualTo(id));
            Assert.That((string?)Check(report, ":name:logicalType")["outcome"], Is.EqualTo(name));
        });
    }

    private static string? Backend(JToken result) => (string?)result["descriptor"]!["backend"];

    private static JToken Check(JObject report, string suffix)
        => report["results"]!.Single(check => ((string?)check["descriptor"]!["executionId"])!.EndsWith(suffix, StringComparison.Ordinal));

    [TestCase("id,name\nnot-an-integer,Alice\n", 0)]
    [TestCase("id,name\n", 0)]
    [TestCase("id,name\n1\n", 0)]
    [TestCase("name,id\nAlice,1\n", 1)]
    [TestCase("id,name,note\n1,Alice,x\n", 1)]
    [TestCase("id\n1\n", 0)]
    public async Task Csv_structure_uses_raw_headers_and_does_not_execute_value_checks(string csv, int expectedExit)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Odcs);
        workspace.Write("orders.csv", csv);
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(expectedExit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That((bool)report["isComplete"]!, Is.True);
        Assert.That((bool)report["passed"]!, Is.EqualTo(expectedExit == 0));
        Assert.That(report["results"]!.All(r => (string?)r["descriptor"]!["category"] == "Constraint"), Is.True);
        Assert.That(File.ReadAllText(source), Is.EqualTo(Odcs));
        Assert.That(File.ReadAllText(Path.Combine(workspace.Path, "orders.csv")), Is.EqualTo(csv));
        using var exclusive = File.Open(Path.Combine(workspace.Path, "orders.csv"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [TestCase(false, false, "name,id\nAlice,1\n", 0)]
    [TestCase(true, true, "id,x,name\n1,x,Alice\n", 0)]
    [TestCase(false, true, "name\nAlice\n", 0)]
    [TestCase(true, false, "other\nx\n", 0)]
    [TestCase(false, false, "other\nx\n", 1)]
    [TestCase(true, true, "name,x,id\nAlice,x,1\n", 1)]
    public async Task Odcs_custom_settings_control_structural_checks(bool additional, bool order, string csv, int expected)
    {
        using var workspace = new CliWorkspace();
        var declaration = $"    customProperties:\n      - vendor: packata\n        property: allowAdditionalProperties\n        value: {additional.ToString().ToLowerInvariant()}\n      - vendor: packata\n        property: enforcePropertyOrder\n        value: {order.ToString().ToLowerInvariant()}\n";
        var source = workspace.Write("contract.yaml", Odcs.Replace("    properties:", declaration + "    properties:"));
        workspace.Write("orders.csv", csv);
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--asset", "orders", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(expected), result.Error + result.Output);
    }

    [Test]
    public async Task Required_header_presence_is_independent_of_optional_columns_and_values()
    {
        using var workspace = new CliWorkspace();
        var descriptor = Odcs.Replace("        logicalType: integer", "        logicalType: integer\n        required: true");
        var source = workspace.Write("contract.yaml", descriptor);
        workspace.Write("orders.csv", "name\nAlice\n");
        var missing = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(missing.ExitCode, Is.EqualTo(1), missing.Error + missing.Output);
        Assert.That(missing.Output, Does.Contain("missingRequired"));
        workspace.Write("orders.csv", "id\nnot-an-integer\n");
        var present = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(present.ExitCode, Is.Zero, present.Error + present.Output);
    }

    [TestCase("true", 0)]
    [TestCase("false", 1)]
    [TestCase("\"true\"", 1)]
    [TestCase("\"false\"", 1)]
    [TestCase("1", 1)]
    public async Task Boolean_extensions_preserve_yaml_scalar_kinds(string value, int expected)
    {
        using var workspace = new CliWorkspace();
        var declaration = $"    customProperties:\n      - vendor: packata\n        property: allowAdditionalProperties\n        value: {value}\n";
        var source = workspace.Write("contract.yaml", Odcs.Replace("    properties:", declaration + "    properties:"));
        workspace.Write("orders.csv", "id,name,extra\n1,Alice,x\n");
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(expected), result.Error + result.Output);
        if (value.StartsWith('"') || value == "1")
        {
            Assert.That(result.Error, Does.Contain("ODCS008"));
            Assert.That(result.Output, Is.Empty);
        }
    }

    [TestCase("exact", "name,id\nAlice,1\n", 1)]
    [TestCase("equal", "name,id\nAlice,1\n", 0)]
    [TestCase("subset", "id,name,x\n1,Alice,x\n", 0)]
    [TestCase("superset", "id\n1\n", 0)]
    [TestCase("equal", "id\n1\n", 1)]
    [TestCase("subset", "id\n1\n", 1)]
    [TestCase("partial", "id,x\n1,x\n", 0)]
    [TestCase("partial", "other\nx\n", 1)]
    public async Task DataPackage_native_matching_is_used(string mode, string csv, int expected)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("package.json", """
            {"name":"sample","resources":[{"name":"orders","path":"orders.csv","format":"csv","dialect":{"header":true,"lineTerminator":"\n"},"schema":{"fieldsMatch":"MODE","fields":[{"name":"id","type":"integer"},{"name":"name","type":"string"}]}}]}
            """.Replace("MODE", mode));
        workspace.Write("orders.csv", csv);
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(expected), result.Error + result.Output);
    }

    [Test]
    public async Task Each_file_is_checked_and_missing_input_is_an_error()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("package.json", """
            {"name":"sample","resources":[{"name":"orders","path":["good.csv","bad.csv"],"format":"csv","dialect":{"header":true,"lineTerminator":"\n"},"schema":{"fields":[{"name":"id","type":"integer"},{"name":"name","type":"string"}]}}]}
            """);
        workspace.Write("good.csv", "id,name\n1,Alice\n");
        workspace.Write("bad.csv", "name,id\nAlice,1\n");
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That(report["results"]!.Select(r => (string?)r["descriptor"]!["sourcePath"]).Distinct().Count(), Is.EqualTo(2));
        var missingSource = workspace.Write("missing.yaml", Odcs);
        var missing = await CliWorkspace.Run("data", "validate", missingSource, "--structure", "--output-format", "json");
        Assert.That(missing.ExitCode, Is.EqualTo(3), missing.Error + missing.Output);
        Assert.That((bool)JObject.Parse(missing.Output)["passed"]!, Is.False);
    }

    [Test]
    public async Task Headerless_input_is_inconclusive_and_never_fabricates_names()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("package.json", """
            {"name":"sample","resources":[{"name":"orders","path":"orders.csv","format":"csv","dialect":{"header":false,"headerRows":[]},"schema":{"fields":[{"name":"id","type":"integer"}]}}]}
            """);
        workspace.Write("orders.csv", "1\n");
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Error + result.Output);
        Assert.That(result.Output, Does.Contain("HEADER_IDENTITY_UNAVAILABLE"));
    }

    [Test]
    public async Task Duplicate_headers_fail_and_invalid_declarations_stop_before_data_access()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Odcs);
        workspace.Write("orders.csv", "id,name,name\n1,Alice,Alice\n");
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        var report = JObject.Parse(result.Output);
        Assert.That((bool)report["passed"]!, Is.False);
        Assert.That(report["results"]!.Any(r => (string?)r["outcome"] == "Failed"), Is.True);
        var invalid = workspace.Write("invalid.yaml", Odcs.Replace("    properties:",
            "    customProperties:\n      - vendor: packata\n        property: enforcePropertyOrder\n        value: invalid\n    properties:").Replace("orders.csv", "does-not-exist.csv"));
        var rejected = await CliWorkspace.Run("data", "validate", invalid, "--structure", "--output-format", "json");
        Assert.That(rejected.ExitCode, Is.EqualTo(1), rejected.Error + rejected.Output);
        Assert.That(rejected.Error, Does.Contain("ODCS008"));
        Assert.That(rejected.Output, Is.Empty);
    }

    [Test]
    public async Task Relationship_requires_target_columns_but_does_not_validate_key_values()
    {
        using var workspace = new CliWorkspace();
        var descriptor = """
            {"name":"shop","resources":[
              {"name":"orders","path":"orders.csv","format":"csv","dialect":{"header":true,"lineTerminator":"\n"},
               "schema":{"fields":[{"name":"customer_id","type":"integer"}],"foreignKeys":[{"fields":["customer_id"],"reference":{"resource":"customers","fields":["id"]}}]}},
              {"name":"customers","path":"customers.csv","format":"csv","dialect":{"header":true,"lineTerminator":"\n"},
               "schema":{"fields":[{"name":"id","type":"integer"}]}}
            ]}
            """;
        var source = workspace.Write("package.json", descriptor);
        workspace.Write("orders.csv", "customer_id\n42\n");
        workspace.Write("customers.csv", "id\n1\n");
        var valid = await CliWorkspace.Run("data", "validate", source, "--structure", "--asset", "orders", "--output-format", "json");
        Assert.That(valid.ExitCode, Is.Zero, valid.Error + valid.Output);
        workspace.Write("customers.csv", "other\n1\n");
        var missingColumn = await CliWorkspace.Run("data", "validate", source, "--structure", "--asset", "orders", "--output-format", "json");
        Assert.That(missingColumn.ExitCode, Is.EqualTo(1), missingColumn.Error + missingColumn.Output);
        var report = JObject.Parse(missingColumn.Output);
        Assert.That(report["results"]!.Single(r => ((string?)r["descriptor"]!["executionId"])!.Contains("relationship"))["outcome"]!.Value<string>(), Is.EqualTo("Failed"));
    }

    [Test]
    public async Task Empty_file_cannot_pass_by_substituting_declared_schema()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Odcs);
        workspace.Write("orders.csv", "");
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(result.ExitCode, Is.Not.Zero, result.Error + result.Output);
        Assert.That((bool)JObject.Parse(result.Output)["passed"]!, Is.False);
    }

    [Test]
    public async Task External_relationship_does_not_block_local_checks_or_produce_a_complete_pass()
    {
        using var workspace = new CliWorkspace();
        var descriptor = ExternalRelationship();
        var source = workspace.Write("contract.yaml", descriptor);
        workspace.Write("orders.csv", "id,name\n1,Alice\n");
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--asset", "orders", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Error + result.Output);
        Assert.That(result.Error, Does.Contain("SEM_EXTERNAL_REFERENCE Warning"));
        var report = JObject.Parse(result.Output);
        Assert.That(report["results"]!.All(r => (string?)r["outcome"] == "Passed"), Is.True);
        Assert.That(report["results"]!.Count(), Is.EqualTo(2));
        Assert.That((bool)report["isComplete"]!, Is.False);
        Assert.That((bool)report["passed"]!, Is.False);
        Assert.That(report["compilationFindings"]!.Any(f => (string?)f["code"] == "SEM_EXTERNAL_REFERENCE" && (string?)f["kind"] == "Unsupported"), Is.True);
        var offline = Packata.Application.Validation.DescriptorValidation.Validate(descriptor,
            layers: Packata.Application.Validation.ValidationLayers.Semantic);
        Assert.That(offline.Valid, Is.False);
        Assert.That(offline.Diagnostics.Any(f => f.Code == "SEM_EXTERNAL_REFERENCE" && f.Severity == Packata.Core.Contracts.MappingSeverity.Error), Is.True);

        workspace.Write("orders.csv", "name,id\nAlice,1\n");
        var reordered = await CliWorkspace.Run("data", "validate", source, "--structure", "--asset", "orders", "--output-format", "json");
        var reorderedReport = JObject.Parse(reordered.Output);
        Assert.That(reorderedReport["results"]!.Any(r => (string?)r["outcome"] == "Failed"), Is.True);
        Assert.That((bool)reorderedReport["hasViolations"]!, Is.True);
    }

    [Test]
    public async Task External_relationship_does_not_hide_other_invalid_declarations()
    {
        using var workspace = new CliWorkspace();
        var descriptor = ExternalRelationship().Replace("    properties:",
            "    customProperties:\n      - vendor: packata\n        property: enforcePropertyOrder\n        value: invalid\n    properties:");
        var source = workspace.Write("contract.yaml", descriptor);
        // No data file exists: malformed declarations must remain fatal before acquisition.
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        Assert.That(result.Error, Does.Contain("ODCS008"));
        Assert.That(result.Output, Is.Empty);
    }

    private static string ExternalRelationship() => Odcs.Replace("        logicalType: string",
        "        logicalType: string\n        relationships:\n          - type: foreignKey\n            to: countries.odcs.yaml#/schema/countries/properties/iso_code");

    [Test]
    public async Task Parquet_native_schema_uses_existing_metadata_extractor()
    {
        using var workspace = new CliWorkspace();
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "iris.parquet"), Path.Combine(workspace.Path, "iris.parquet"));
        var source = workspace.Write("package.json", """
            {"name":"iris","resources":[{"name":"flowers","path":"iris.parquet","format":"parquet","schema":{"fieldsMatch":"partial","fields":[{"name":"Sepal.Length","type":"string"}]}}]}
            """);
        var result = await CliWorkspace.Run("data", "validate", source, "--structure", "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        Assert.That(result.Output, Does.Contain("schemaType"));
    }
}
