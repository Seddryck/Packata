using System.Text.Json;
using NUnit.Framework;
using Packata.AdapterMapping;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Packata.OpenDataContract.Testing.Serialization.Yaml;

public class MetadataYamlConverterTests
{
    [Test]
    public void Implicit_scalar_style_resolves_numbers_but_quoted_values_remain_text()
    {
        var scalar = new Scalar("001");
        Assert.That(MetadataYamlConverter.ReadScalar(scalar, "value"), Is.EqualTo(1L));
        var quoted = new Scalar(null, null, "001", ScalarStyle.SingleQuoted, false, true);
        Assert.That(MetadataYamlConverter.ReadScalar(quoted, "value"), Is.EqualTo("001"));
    }

    [Test]
    public void Alias_resolution_is_delegated_to_the_enclosing_deserializer()
    {
        var parser = Start("*shared");
        var shared = new object();
        var result = MetadataYamlConverter.Reader.ReadYaml(parser, typeof(object), type =>
        {
            Assert.That(type, Is.EqualTo(typeof(object)));
            Assert.That(parser.Consume<AnchorAlias>().Value.Value, Is.EqualTo("shared"));
            return shared;
        });
        Assert.That(result, Is.SameAs(shared));
    }

    [Test]
    public void Metadata_nesting_limit_allows_64_levels_and_rejects_65()
    {
        static object? Nested(int depth) => MetadataYamlConverter.Read(
            Start(new string('[', depth) + "0" + new string(']', depth)), _ => null, "value");

        Assert.That(Nested(64), Is.InstanceOf<object[]>());
        var error = Assert.Throws<YamlException>(() => Nested(65));
        Assert.That(error!.Message, Does.Contain("value[0]").And.Contain("64 levels"));
    }

    [Test]
    public void Null_examples_do_not_create_a_single_element_list()
    {
        var value = MetadataYamlConverter.Reader.ReadYaml(Start("null"), typeof(List<object>), _ => null);
        Assert.That(value, Is.Null);
    }

    [Test]
    public void Writer_rejects_read_operations_and_mismatched_values()
    {
        var writer = MetadataYamlConverter.Writer;
        Assert.Throws<NotSupportedException>(() => writer.ReadYaml(Start("1"), typeof(JsonElement), _ => null));
        var emitter = new Emitter(new StringWriter());
        Assert.Throws<YamlException>(() => writer.WriteYaml(emitter, "1", typeof(JsonElement), null!));
        Assert.Throws<YamlException>(() => writer.WriteYaml(emitter, JsonSerializer.SerializeToElement(1), typeof(string), null!));
    }

    private static Parser Start(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        return parser;
    }
}
