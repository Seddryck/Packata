using System.Text;
using System.Text.Json;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.DataPackage.Mapping;
using Packata.DataPackage.Serialization;
using Packata.DataPackage.Validation;

namespace Packata.DataPackage.Testing;

public class NumericMetadataTests
{
    private static DataPackage Load(string constraints, SerializationFormat format)
    {
        var input = """
            {"name":"demo","resources":[{"name":"r","path":"r.csv","schema":{"fields":[
              {"name":"x","type":"number","example":1e400,"packata:customProperties":[
                {"property":"nested","value":{"items":[1e-400]}}],"constraints":
            """ + constraints + "} ]}}]}";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        return new DataPackageFactory().LoadFromStream(stream, format);
    }

    [Test]
    public void Duplicate_json_bounds_are_rejected_before_one_can_replace_the_other()
    {
        var error = Assert.Throws<Newtonsoft.Json.JsonSerializationException>(() =>
            Load("""{"minimum":1e-400,"minimum":0}""", SerializationFormat.Json));
        Assert.That(error!.Message, Does.Contain("Duplicate metadata property 'minimum'"));
    }

    [Test]
    public void Negative_zero_survives_json_metadata_mapping()
    {
        var package = Load("""{"minimum":-0}""", SerializationFormat.Json);
        var field = new DataPackageMapper().Map(package).RequireValue().Assets[0].Schema!.Fields[0];
        var json = JsonSerializer.SerializeToElement(field.ToJsonSchema());
        Assert.That(json.GetProperty("minimum").GetRawText(), Is.EqualTo("-0"));
    }

    [TestCase(SerializationFormat.Yaml)]
    [TestCase(SerializationFormat.Json)]
    public void Preserve_unrepresentable_tokens_and_fail_required_validation(SerializationFormat format)
    {
        var package = Load("""{"minimum":1e-400,"maximum":1e400,"enum":[9223372036854775808,0.123456789012345678901234567891,0,null,"1e400"]}""", format);
        var result = new DataPackageMapper().Map(package);
        var schema = result.RequireValue().Assets[0].Schema!.Fields[0].ToJsonSchema();
        var json = JsonSerializer.SerializeToElement(schema);
        Assert.That(json.GetProperty("minimum").GetRawText(), Is.EqualTo("1e-400"));
        Assert.That(json.GetProperty("maximum").GetRawText(), Is.EqualTo("1e400"));
        Assert.That(json.GetProperty("enum").GetRawText(), Is.EqualTo("""[9223372036854775808,0.123456789012345678901234567891,0,null,"1e400"]"""));
        var warnings = result.Diagnostics.Where(d => d.Severity == MappingSeverity.Warning).ToArray();
        Assert.That(warnings.Any(d => d.Code == "NUM002" && d.SourcePath.EndsWith(".enum[0]")), Is.True);
        Assert.That(warnings.Count(d => d.Code == "NUM003"), Is.EqualTo(4));
        Assert.That(warnings.Any(d => d.Code == "NUM001" && d.SourcePath.EndsWith(".value.items[0]")), Is.True);
        Assert.That(warnings.Any(d => d.Code == "NUM001" && d.SourcePath.EndsWith(".example")), Is.True);
        var issues = DataPackageValidator.Validate(package).Issues;
        Assert.That(issues.Any(i => i.Code == "NUM005" && i.Path == "$.resources[0].schema.fields[0].constraints.minimum"), Is.True);
    }

    [TestCase(SerializationFormat.Yaml)]
    [TestCase(SerializationFormat.Json)]
    public void Exponent_preserves_the_number_kind_in_the_value_domain(SerializationFormat format)
    {
        var package = Load("""{"enum":[1e2,0.29]}""", format);
        var field = new DataPackageMapper().Map(package).RequireValue().Assets[0].Schema!.Fields[0];
        Assert.That(field.ValueDomain!.AllowedValues![0].Kind, Is.EqualTo(ScalarKind.Number));
        var json = JsonSerializer.SerializeToElement(field.ToJsonSchema());
        Assert.That(json.GetProperty("enum")[0].GetRawText(), Is.EqualTo("100.0"));
    }

    [TestCase(SerializationFormat.Yaml)]
    [TestCase(SerializationFormat.Json)]
    public void Preserve_adjacent_integers_decimal_and_number_kind(SerializationFormat format)
    {
        var package = Load("""{"minimum":9007199254740993.0,"maximum":9223372036854775807,"enum":[9007199254740992,9007199254740993,0.29]}""", format);
        var field = new DataPackageMapper().Map(package).RequireValue().Assets[0].Schema!.Fields[0];
        var json = JsonSerializer.SerializeToElement(field.ToJsonSchema());
        Assert.That(json.GetProperty("minimum").GetRawText(), Is.EqualTo("9007199254740993.0"));
        Assert.That(json.GetProperty("maximum").GetInt64(), Is.EqualTo(long.MaxValue));
        Assert.That(json.GetProperty("enum").GetRawText(), Is.EqualTo("[9007199254740992,9007199254740993,0.29]"));
    }
}
