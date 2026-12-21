using System.Text;
using NUnit.Framework;
using Packata.DataPackage.Serialization;

namespace Packata.DataPackage.Testing.Serialization;

public class StandaloneDescriptorTests
{
    private const string JsonSchema = """
        {"missingValues":["NA",""],"fields":[
          {"name":"id","type":"integer","constraints":{"required":true}},
          {"name":"date","type":"date","format":"%Y/%m/%d"},
          {"name":"status","type":"string","categories":["open","closed"]}
        ]}
        """;
    private const string YamlSchema = """
        missingValues: [NA, ""]
        fields:
          - { name: id, type: integer, constraints: { required: true } }
          - { name: date, type: date, format: "%Y/%m/%d" }
          - { name: status, type: string, categories: [open, closed] }
        """;
    private const string JsonDialect = """{"delimiter":";","header":false,"quoteChar":"'","skipInitialSpace":true}""";
    private const string YamlDialect = """
        delimiter: ";"
        header: false
        quoteChar: "'"
        skipInitialSpace: true
        """;

    [TestCase(SerializationFormat.Json)]
    [TestCase(SerializationFormat.Yaml)]
    public void StandaloneDescriptors_PreserveMetadata(SerializationFormat format)
    {
        var factory = new DataPackageFactory();
        var schema = format == SerializationFormat.Json ? JsonSchema : YamlSchema;
        var dialect = format == SerializationFormat.Json ? JsonDialect : YamlDialect;
        var resource = format == SerializationFormat.Json
            ? $$"""{"name":"observations","format":"csv","schema":{{schema}},"dialect":{{dialect}}}"""
            : $"name: observations\nformat: csv\nschema:\n  {schema.Replace("\n", "\n  ")}\ndialect:\n  {dialect.Replace("\n", "\n  ")}";

        var result = factory.LoadResourceFromStream(StreamOf(resource), format);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Name, Is.EqualTo("observations"));
            Assert.That(result.Format, Is.EqualTo("csv"));
            Assert.That(result.Encoding, Is.EqualTo("utf-8"));
            Assert.That(result.Paths, Is.Empty);
            Assert.That(result.Data, Is.Null);
        }
        AssertSchema(result.Schema!);
        AssertSchema(factory.LoadSchemaFromStream(StreamOf(schema), format));
        AssertDialect(result.Dialect!);
        AssertDialect(factory.LoadDialectFromStream(StreamOf(dialect), format));
    }

    [TestCase(SerializationFormat.Json, "[]")]
    [TestCase(SerializationFormat.Json, "null")]
    [TestCase(SerializationFormat.Yaml, "[]")]
    [TestCase(SerializationFormat.Yaml, "null")]
    public void StandaloneDescriptors_RejectNonObjects(SerializationFormat format, string document)
    {
        var factory = new DataPackageFactory();
        Assert.That(() => factory.LoadResourceFromStream(StreamOf(document), format), Throws.Exception);
        Assert.That(() => factory.LoadSchemaFromStream(StreamOf(document), format), Throws.Exception);
        Assert.That(() => factory.LoadDialectFromStream(StreamOf(document), format), Throws.Exception);
    }

    private static void AssertSchema(Schema schema)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(schema.MissingValues!.Select(value => value.Value), Is.EqualTo(new[] { "NA", "" }));
            Assert.That(schema.Fields[0], Is.TypeOf<IntegerField>());
            Assert.That(schema.Fields[0].Constraints!.Any<RequiredConstraint>(), Is.True);
            Assert.That(schema.Fields[1], Is.TypeOf<DateField>());
            Assert.That(schema.Fields[1].Format, Is.EqualTo("%Y/%m/%d"));
            Assert.That(schema.Fields[2], Is.TypeOf<StringField>());
            Assert.That(schema.Fields[2].Categories!.Select(category => category.Value), Is.EqualTo(new[] { "open", "closed" }));
        }
    }

    private static void AssertDialect(TableDialect dialect)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialect, Is.TypeOf<TableDelimitedDialect>());
            Assert.That(dialect.Delimiter, Is.EqualTo(";"));
            Assert.That(dialect.Header, Is.False);
            Assert.That(dialect.QuoteChar, Is.EqualTo("'"));
            Assert.That(dialect.SkipInitialSpace, Is.True);
            Assert.That(dialect.DoubleQuote, Is.True);
            Assert.That(dialect.LineTerminator, Is.EqualTo("\r\n"));
        }
    }

    private static Stream StreamOf(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));
}
