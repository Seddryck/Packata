using Moq;
using NUnit.Framework;
using Packata.Core.Storage;
using Packata.OpenDataContract.Mapping;
using Packata.OpenDataContract.Serialization.Yaml;
using Packata.OpenDataContract.ServerTypes;
using YamlDotNet.Core;

namespace Packata.OpenDataContract.Testing.Serialization.Yaml;

public class V32ValidationTests
{
    [Test]
    public void Options_without_a_logical_type_do_not_imply_numeric_constraints()
    {
        var document = Deserialize(ContractWithProperty("""
            name: code
            logicalTypeOptions: {minimum: 1e400}
            """));
        var field = document.Schema[0].Properties[0];
        Assert.That(field.LogicalType, Is.TypeOf<Types.UnspecifiedLogicalType>());
        Assert.That(field.RetainedBounds, Is.Empty);
    }

    [Test]
    public void Map_keys_and_values_keep_independent_numeric_bounds()
    {
        var document = Deserialize(ContractWithProperty("""
            name: readings
            logicalType: map
            map:
              key: {name: key, logicalType: integer, logicalTypeOptions: {maximum: 9223372036854775808}}
              value: {name: value, logicalType: number, logicalTypeOptions: {minimum: 1e-400}}
            """));
        var serialized = new DataContractSerializer().Serialize(document);
        var map = Deserialize(serialized).Schema[0].Properties[0].Map!;
        Assert.That(map.Key.RetainedBounds["maximum"].GetRawText(), Is.EqualTo("9223372036854775808"));
        Assert.That(map.Value.RetainedBounds["minimum"].GetRawText(), Is.EqualTo("1e-400"));
    }

    [Test]
    public void Null_unit_is_diagnosed_instead_of_treated_as_an_absent_declaration()
    {
        var document = Deserialize(ContractWithProperty("""
            name: reading
            logicalType: number
            customProperties: [{vendor: packata, property: unit, value: null}]
            """));
        Assert.That(document.ToCanonicalContract().Diagnostics.Select(d => d.Code), Does.Contain("MEASUREMENT_VALUE"));
    }

    [Test]
    public void Table_quality_metadata_keeps_text_parameters_and_policy_after_yaml_conversion()
    {
        var document = Deserialize("""
            apiVersion: v3.2.0
            kind: DataContract
            id: sample
            version: 1.0.0
            status: active
            schema:
              - name: orders
                properties: [{name: region, logicalType: string}]
                quality:
                  - description: Regional check
                    customProperties:
                      - {vendor: packata, property: decisionPolicy, value: strict}
                      - vendor: packata
                        property: scopes
                        value:
                          regional: {property: region, operator: equals, parameters: {value: regionCode}}
            """);
        var rule = document.ToCanonicalContract().RequireValue().Assets.Single().QualityRules.Single();
        Assert.That(rule.DecisionPolicy, Is.EqualTo("strict"));
        Assert.That(rule.Scopes["regional"].Parameters["value"], Is.EqualTo("regionCode"));
    }

    [TestCase("scopes", "ODCS_QUALITY_SCOPE")]
    [TestCase("decisionPolicy", "ODCS_QUALITY_POLICY")]
    public void Numeric_quality_metadata_is_rejected_when_a_mapping_or_policy_name_is_required(string name, string code)
    {
        var rule = new DataQualityRule { CustomProperties = [new() { Vendor = "packata", Property = name, Value = 0.1m }] };
        var contract = new DataContract { Id = "demo", Schema = [new SchemaObject { Name = "orders", Quality = [rule] }] };
        Assert.That(contract.ToCanonicalContract().Diagnostics.Select(d => d.Code), Does.Contain(code));
    }

    [Test]
    public void Explicit_float_enum_and_yaml_only_examples_preserve_their_types()
    {
        var yaml = ContractWithProperty("""
            name: reading
            logicalType: number
            enum: [{value: !!float 2}]
            examples: [!!str 001, +3, .25, !!float +4, !!int '5']
            """);
        var field = Deserialize(yaml).Schema[0].Properties[0];
        Assert.That(field.Enum![0].Value, Is.TypeOf<decimal>().And.EqualTo(2m));
        Assert.That(field.Examples, Is.EqualTo(new object[] { "001", 3L, 0.25m, 4m, 5L }));
    }

    [TestCase("+9223372036854775808")]
    [TestCase("+1e400")]
    public void Out_of_range_yaml_only_examples_identify_the_element(string literal)
    {
        var yaml = ContractWithProperty($"name: reading\nlogicalType: number\nexamples: [0, {literal}]");
        var error = Assert.Throws<YamlException>(() => Deserialize(yaml));
        Assert.That(error!.ToString(), Does.Contain("NUM005").And.Contain("examples[1]"));
    }

    [TestCase("invalid")]
    [TestCase("0")]
    [TestCase("-0.01")]
    public void Mapper_rejects_invalid_steps_in_programmatically_created_contracts(string step)
    {
        var field = new SchemaProperty { Name = "x" };
        field.SetLogicalType("number", new() { ["multipleOf"] = step });
        var document = new DataContract { Id = "demo", Schema = [new SchemaObject { Name = "r", Properties = [field] }] };
        var error = Assert.Throws<ArgumentException>(() => document.ToCanonicalContract());
        Assert.That(error!.Message, Does.Contain("NUM005").And.Contain("multipleOf"));
    }

    [TestCase("number", "minimum", "1e-400")]
    [TestCase("number", "maximum", "1e100")]
    [TestCase("number", "maximum", "1e400")]
    [TestCase("number", "multipleOf", "1e-400")]
    [TestCase("integer", "minimum", "9223372036854775808")]
    [TestCase("integer", "exclusiveMaximum", "2147483648")]
    public void Retained_bounds_survive_native_serialization(string type, string key, string literal)
    {
        var yaml = ContractWithProperty($"name: reading\nlogicalType: {type}\nlogicalTypeOptions: {{{key}: {literal}}}");
        var document = Deserialize(yaml);
        var serialized = new DataContractSerializer().Serialize(document);
        Assert.That(serialized, Does.Contain($"{key}: {literal}"));
        var restored = Deserialize(serialized);
        Assert.That(restored.Schema[0].Properties[0].LogicalType, Is.Not.Null);
        var mapped = restored.ToCanonicalContract();
        var field = mapped.RequireValue().Assets[0].Schema!.Fields[0];
        var bound = field.Constraints.Single(c => c.Kind == key);
        Assert.That(((System.Text.Json.JsonElement)bound.Value!).GetRawText(), Is.EqualTo(literal));
        Assert.That(mapped.Diagnostics.Single(d => d.Code == "NUM003").SourcePath, Does.EndWith($"/logicalTypeOptions/{key}"));
    }

    [Test]
    public void Typed_numeric_models_reject_bounds_that_cannot_round_trip()
    {
        Assert.That(() => new Types.IntegerLogicalType(new() { ["maximum"] = "2147483648" }),
            Throws.TypeOf<YamlException>().With.Message.Contains("NUM005"));
        Assert.That(() => new Types.NumberLogicalType(new() { ["minimum"] = "1e-400" }),
            Throws.TypeOf<YamlException>().With.Message.Contains("NUM005"));
        var integers = new Types.IntegerLogicalType(new() { ["minimum"] = "-2147483648", ["maximum"] = "2147483647" });
        Assert.That(integers.Minimum, Is.EqualTo(int.MinValue));
        Assert.That(integers.Maximum, Is.EqualTo(int.MaxValue));
    }

    [Test]
    public void Non_numeric_bounds_do_not_become_zero()
    {
        Assert.That(new Types.IntegerLogicalType(new() { ["maximum"] = "unknown" }).Maximum, Is.Null);
        Assert.That(new Types.NumberLogicalType(new() { ["minimum"] = "unknown" }).Minimum, Is.Null);
    }

    [TestCase("precision: 2147483648")]
    [TestCase("multipleOf: +0")]
    [TestCase("multipleOf: 0")]
    [TestCase("multipleOf: -1e-400")]
    [TestCase("scale: 9999999999999999999999999999999999")]
    public void Invalid_numeric_options_still_fail(string option)
    {
        var yaml = ContractWithProperty($"name: reading\nlogicalType: number\nlogicalTypeOptions: {{{option}}}");
        Assert.That(Assert.Throws<YamlException>(() => Deserialize(yaml))!.Message, Does.Contain("NUM005"));
    }

    [TestCase("enum: [{value: 9223372036854775808}]", "NUM005", "enum.value")]
    [TestCase("quality: [{mustBeBetween: [1e-400, 1]}]", "NUM005", "quality.mustBeBetween[0]")]
    [TestCase("quality: [{mustBe: .inf}]", "NUM007", "quality.mustBe")]
    public void Unsupported_numeric_declarations_report_the_operand(string declaration, string code, string path)
    {
        var yaml = ContractWithProperty("name: reading\nlogicalType: number\n" + declaration);
        var exception = Assert.Throws<YamlException>(() => Deserialize(yaml));
        Assert.That(exception!.ToString(), Does.Contain(code).And.Contain(path));
    }

    private static IEnumerable<TestCaseData> InvalidProperties()
    {
        yield return Invalid("""
            name: status
            logicalType: string
            enum: []
            """, "at least one value");
        yield return Invalid("""
            name: status
            logicalType: string
            enum:
              - label: Missing
            """, "required value");
        yield return Invalid("""
            name: status
            logicalType: string
            enum:
              - value: active
              - value: active
            """, "duplicate enum value");
        yield return Invalid("""
            name: quantity
            logicalType: integer
            enum:
              - value: many
            """, "incompatible");
        yield return Invalid("""
            name: embedding
            logicalType: vector
            """, "positive integer");
        yield return Invalid("""
            name: embedding
            logicalType: vector
            logicalTypeOptions:
              dimensions: 0
            """, "positive integer");
        yield return Invalid("""
            name: amount
            logicalType: number
            semanticType: metric
            """, "semanticType");
        yield return Invalid("""
            name: status
            logicalType: string
            synonyms:
              - description: Missing name
            """, "requires a non-empty synonym");
    }

    [TestCaseSource(nameof(InvalidProperties))]
    public void Deserialize_InvalidPropertyConstraint_IdentifiesProperty(string propertyYaml, string expectedDiagnostic)
    {
        var exception = Assert.Throws<YamlException>(() => Deserialize(ContractWithProperty(propertyYaml)));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("schema/orders/properties"));
            Assert.That(exception.Message, Does.Contain(expectedDiagnostic));
        });
    }

    [Test]
    public void Deserialize_OmittedDefaultsAndExplicitNestedDeprecation_AppliesConsistently()
    {
        const string yaml = """
            apiVersion: v3.2.0
            kind: DataContract
            id: defaults
            version: 1.0.0
            status: active
            schema:
              - name: orders
                properties:
                  - name: address
                    logicalType: object
                    properties:
                      - name: old_postcode
                        logicalType: string
                        deprecated: true
            servers:
              - server: local
                type: local
                path: data.csv
                format: csv
            """;

        var contract = Deserialize(yaml);
        var outer = contract.Schema[0].Properties[0];
        var nested = outer.Properties[0];

        Assert.Multiple(() =>
        {
            Assert.That(contract.Schema[0].Deprecated, Is.False);
            Assert.That(outer.Deprecated, Is.False);
            Assert.That(outer.SemanticType, Is.EqualTo("column"));
            Assert.That(nested.Deprecated, Is.True);
            Assert.That(nested.SemanticType, Is.EqualTo("column"));
            Assert.That(((LocalFilesServer)contract.Servers[0]).Encoding, Is.EqualTo("UTF-8"));
        });
    }

    [Test]
    public void Deserialize_NonstandardEncodingOnSupportedServer_PreservesValue()
    {
        const string yaml = """
            apiVersion: v3.2.0
            kind: DataContract
            id: encoding
            version: 1.0.0
            status: active
            servers:
              - server: archive
                type: s3
                location: s3://archive
                format: csv
                encoding: x-enterprise-ebcdic
            """;

        var contract = Deserialize(yaml);

        Assert.That(((S3Server)contract.Servers[0]).Encoding, Is.EqualTo("x-enterprise-ebcdic"));
    }

    [Test]
    public void Deserialize_EncodingOnUnsupportedServer_RejectsItsServerPath()
    {
        const string yaml = """
            apiVersion: v3.2.0
            kind: DataContract
            id: encoding
            version: 1.0.0
            status: active
            servers:
              - server: warehouse
                type: sqlserver
                host: database
                encoding: UTF-8
            """;

        var exception = Assert.Throws<YamlException>(() => Deserialize(yaml));

        Assert.That(exception!.Message, Does.Contain("$/servers[0]").And.Contain("does not permit encoding"));
    }

    [Test]
    public void Deserialize_SynonymsOutsideSchema_RejectsTheirLocation()
    {
        const string yaml = """
            apiVersion: v3.2.0
            kind: DataContract
            id: synonyms
            version: 1.0.0
            status: active
            synonyms:
              - synonym: invalid
            """;

        var exception = Assert.Throws<YamlException>(() => Deserialize(yaml));

        Assert.That(exception!.Message, Does.Contain("$").And.Contain("only permitted"));
    }

    private static TestCaseData Invalid(string propertyYaml, string expectedDiagnostic)
        => new(propertyYaml, expectedDiagnostic);

    private static string ContractWithProperty(string propertyYaml)
    {
        var lines = propertyYaml.Split('\n');
        var indented = string.Join(Environment.NewLine,
            new[] { $"      - {lines[0].TrimEnd('\r')}" }
                .Concat(lines.Skip(1).Select(line => $"        {line.TrimEnd('\r')}")));
        return $$"""
            apiVersion: v3.2.0
            kind: DataContract
            id: invalid
            version: 1.0.0
            status: active
            schema:
              - name: orders
                properties:
            {{indented}}
            """;
    }

    private static DataContract Deserialize(string yaml)
    {
        var serializer = new DataContractSerializer();
        using var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml)));
        return serializer.Deserialize(reader, Mock.Of<IDocumentContainer>(), new StorageProvider());
    }
}
