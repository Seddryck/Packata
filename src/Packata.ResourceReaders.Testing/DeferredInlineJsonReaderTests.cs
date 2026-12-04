using System.Text;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.DataPackage;
using Packata.DataPackage.Mapping;

namespace Packata.ResourceReaders.Testing;

public class DeferredInlineJsonReaderTests
{
    [Test]
    public async Task Named_rows_use_schema_order_and_types_and_preserve_missing_and_null_cells()
    {
        var (endpoint, schema) = Load("""
            {"resources":[{"name":"inline","data":[{"name":"Alice","id":"7","score":null},
              {"score":1.5,"id":2,"ignored":true},[3,null,2.5]],
              "schema":{"fields":[{"name":"id","type":"integer"},{"name":"name","type":"string"},{"name":"score","type":"number"}]}}]}
            """);
        using var reader = await new ResourceReaderFactory().OpenAsync(endpoint, schema);
        Assert.That(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName), Is.EqualTo(new[] { "id", "name", "score" }));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(int)));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(7));
        Assert.That(reader.GetString(1), Is.EqualTo("Alice"));
        Assert.That(reader.IsDBNull(2), Is.True);

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(2));
        Assert.That(reader.IsDBNull(1), Is.True);
        Assert.That(reader.GetValue(2), Is.EqualTo(1.5));

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(3));
        Assert.That(reader.IsDBNull(1), Is.True);
        Assert.That(reader.GetValue(2), Is.EqualTo(2.5));
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public async Task Schema_less_reader_infers_names_and_returns_the_buffered_first_row()
    {
        var (endpoint, _) = Load("""
            {"resources":[{"name":"inline","data":[{"code":"001","active":true,"date":"2026-01-02T03:04:05Z",
              "tags":["x",null],"details":{"city":"Liège"}},{"extra":0,"active":null,"code":8}]}]}
            """);
        using var reader = await new ResourceReaderFactory().OpenAsync(endpoint);
        Assert.That(Enumerable.Range(0, reader.FieldCount).Select(reader.GetName),
            Is.EqualTo(new[] { "code", "active", "date", "tags", "details" }));
        Assert.That(reader.Read(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(reader.GetValue(0), Is.EqualTo("001"));
            Assert.That(reader.GetValue(1), Is.EqualTo(true));
            Assert.That(reader.GetValue(2), Is.EqualTo("2026-01-02T03:04:05Z"));
            Assert.That(reader.GetValue(3), Is.EqualTo(new object?[] { "x", null }));
            Assert.That(((IDictionary<string, object?>)reader.GetValue(4))["city"], Is.EqualTo("Liège"));
        });
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetValue(0), Is.EqualTo(8L));
        Assert.That(Enumerable.Range(1, 4).All(reader.IsDBNull), Is.True);
        Assert.That(reader.Read(), Is.False);
    }

    [TestCase("[11,12]", "schema defines 1 fields")]
    [TestCase("""{"id":"invalid"}""", "invalid")]
    [TestCase("true", "string-keyed object or positional array")]
    public async Task Invalid_rows_are_reported_only_when_read(string invalid, string detail)
    {
        var rows = string.Join(",", Enumerable.Repeat("[1]", 10).Append(invalid));
        var (endpoint, schema) = Load($$$"""
            {"resources":[{"name":"inline","data":[{{{rows}}}],"schema":{"fields":[{"name":"id","type":"integer"}]}}]}
            """);
        var factory = new ResourceReaderFactory();
        using var reader = await factory.OpenAsync(endpoint, schema);
        Assert.That(reader.FieldCount, Is.EqualTo(1));
        Assert.That(reader.GetName(0), Is.EqualTo("id"));
        for (var index = 0; index < 10; index++)
            Assert.That(reader.Read(), Is.True);

        Assert.That(() => reader.Read(), Throws.TypeOf<InlineJsonRowException>()
            .With.Message.Contains("row 11").And.Message.Contains(detail));

        using var reopened = await factory.OpenAsync(endpoint, schema);
        Assert.That(reopened.Read(), Is.True);
        Assert.That(reopened.GetInt32(0), Is.EqualTo(1));
    }

    [TestCase("[]", false, 0)]
    [TestCase("[]", true, 1)]
    [TestCase("[{}]", false, 0)]
    public async Task Empty_data_and_objects_expose_the_expected_schema(string data, bool useSchema, int count)
    {
        var (endpoint, schema) = Load($$$"""
            {"resources":[{"name":"inline","data":{{{data}}},"schema":{"fields":[{"name":"id","type":"integer"}]}}]}
            """);
        using var reader = await new ResourceReaderFactory().OpenAsync(endpoint, useSchema ? schema : null);
        Assert.That(reader.FieldCount, Is.EqualTo(count));
        Assert.That(reader.Read(), Is.EqualTo(data == "[{}]"));
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public async Task Inline_rows_support_comments_and_trailing_commas()
    {
        var (endpoint, schema) = Load("""
            {"resources":[{"name":"inline","data":[/* first */ [1,], {"id":2,},],
              "schema":{"fields":[{"name":"id","type":"integer"}]}}],}
            """);
        using var reader = await new ResourceReaderFactory().OpenAsync(endpoint, schema);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(1));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(2));
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public void Positional_rows_without_a_schema_are_rejected()
    {
        var (endpoint, _) = Load("""{"resources":[{"name":"inline","data":[[1]]}]}""");
        Assert.That(async () => await new ResourceReaderFactory().OpenAsync(endpoint),
            Throws.TypeOf<ArgumentException>().With.Message.Contains("require a schema"));
    }

    private static (DataEndpoint Endpoint, DataSchema? Schema) Load(string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var contract = new DataPackageFactory().LoadFromStream(stream).ToCanonicalContract().RequireValue();
        return (contract.Endpoints.Single(), contract.Assets.Single().Schema);
    }
}
