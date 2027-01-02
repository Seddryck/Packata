using NUnit.Framework;
using Packata.DataPackage.Serialization.Yaml;

namespace Packata.DataPackage.Testing.Serialization.Yaml;

internal class ConstraintsConverterTests : BaseConverterTests<ConstraintsConverter, FieldConstraintCollection>
{
    public ConstraintsConverterTests()
        : base("constraints") { }

    [Test]
    public void Preserves_yaml_only_number_spellings_and_explicit_scalar_tags()
    {
        var wrapper = Deserializer.Deserialize<Wrapper>("constraints: {enum: [+42, .25, 0007, !!str 123, !!float 42, !!int '12']}");
        var values = ((EnumConstraint)wrapper.Object![0]).Value;
        Assert.That(values, Is.EqualTo(new object[] { 42L, 0.25m, 7L, "123", 42m, 12L }));
        Assert.That(values[4], Is.TypeOf<decimal>());
    }

    [Test]
    public void Integer_lengths_accept_exact_values_without_rounding()
    {
        var wrapper = Deserializer.Deserialize<Wrapper>("constraints: {minLength: 0, maxLength: 2147483647}");
        Assert.That(wrapper.Object!.Get<MinLengthConstraint>()!.Value, Is.Zero);
        Assert.That(wrapper.Object.Get<MaxLengthConstraint>()!.Value, Is.EqualTo(int.MaxValue));
    }

    [TestCase("maxLength: 2147483648", "NUM005")]
    [TestCase("minimum: .nan", "NUM007")]
    [TestCase("maximum: !!int 1.2", "NUM005")]
    [TestCase("minimum: +1e-400", "NUM005")]
    [TestCase("minLength: 0.5", "NUM005")]
    public void Rejects_unsafe_conversion_at_the_constraint(string declaration, string code)
    {
        var error = Assert.Throws<YamlDotNet.Core.YamlException>(() =>
            Deserializer.Deserialize<Wrapper>("constraints: {" + declaration + "}"));
        Assert.That(error!.ToString(), Does.Contain(code).And.Contain("constraints." + declaration.Split(':')[0]));
    }

    [Test]
    public void ReadYaml_StructuredConstraints_PreservesValues()
    {
        const string yaml = """
            constraints:
              enum: [apple, 2, true, null]
              jsonSchema:
                type: object
                properties:
                  value:
                    type: integer
            """;

        var wrapper = Deserializer.Deserialize<Wrapper>(yaml);

        Assert.That(wrapper.Object, Has.Count.EqualTo(2));
        var enumeration = wrapper.Object![0] as EnumConstraint;
        var schema = wrapper.Object[1] as JsonSchemaConstraint;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enumeration, Is.Not.Null);
            Assert.That(enumeration!.Value.Take(3).Select(Convert.ToString), Is.EqualTo(new[] { "apple", "2", "True" }));
            Assert.That(enumeration.Value[3], Is.Null);
            Assert.That(schema, Is.Not.Null);
            Assert.That(schema!.Value["type"], Is.EqualTo("object"));
            Assert.That(schema.Value["properties"], Is.InstanceOf<IReadOnlyDictionary<string, object?>>());
        }
    }
}
