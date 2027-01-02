using NUnit.Framework;
using Packata.OpenDataContract.Serialization.Yaml;
using Packata.OpenDataContract.Types;
using YamlDotNet.RepresentationModel;

namespace Packata.OpenDataContract.Testing.Serialization.Yaml;

public class PackataPropertyValuesTests
{
    [TestCase("null")]
    [TestCase("{logicalType: number}")]
    [TestCase("{logicalType: number, logicalTypeOptions: null}")]
    public void Missing_source_options_leave_the_typed_bound_intact(string syntax)
    {
        var field = new SchemaProperty { Name = "amount" };
        field.SetLogicalType("number", new() { ["minimum"] = 0.25m });
        Normalize(field, syntax);
        Assert.That(((NumberLogicalType)field.LogicalType!).Minimum, Is.EqualTo(0.25m));
        Assert.That(field.RetainedBounds, Is.Empty);
    }

    [TestCase("key")]
    [TestCase("value")]
    public void A_bound_declared_on_one_map_member_never_leaks_to_the_other(string member)
    {
        var key = new SchemaProperty { Name = "key" };
        var value = new SchemaProperty { Name = "value" };
        key.SetLogicalType("number", new() { ["minimum"] = 1m });
        value.SetLogicalType("number", new() { ["minimum"] = 2m });
        var field = new SchemaProperty { Name = "readings", Map = new() { Key = key, Value = value } };
        Normalize(field, "{map: {" + member + ": {logicalType: number, logicalTypeOptions: {minimum: 1e400}}}}");
        var selected = member == "key" ? key : value;
        var other = member == "key" ? value : key;
        Assert.That(selected.RetainedBounds["minimum"].GetRawText(), Is.EqualTo("1e400"));
        Assert.That(other.RetainedBounds, Is.Empty);
        Assert.That(((NumberLogicalType)other.LogicalType!).Minimum, Is.EqualTo(member == "key" ? 2m : 1m));
    }

    private static void Normalize(SchemaProperty field, string syntax)
    {
        var contract = new DataContract { Schema = [new SchemaObject { Name = "orders", Properties = [field] }] };
        var yaml = new YamlStream();
        yaml.Load(new StringReader("schema: [{properties: [" + syntax + "]}]"));
        PackataPropertyValues.Normalize(contract, (YamlMappingNode)yaml.Documents[0].RootNode);
    }
}
