using Newtonsoft.Json;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.DataPackage.Mapping;
using Packata.DataPackage.Validation;

namespace Packata.DataPackage.Testing.Serialization;

public class DeferredInlineJsonTests
{
    [Test]
    public void Loading_validating_and_mapping_keep_inline_values_deferred()
    {
        var package = Load("""
            {"resources":[
              {"Data":[{"data":1},{"city":"Liège"}],"name":"first","title":"First resource"},
              {"data":[[2]],"name":"second","schema":{"fields":[{"name":"id","type":"integer"}]}},
              {"data":null,"name":"external","path":"external.csv"}
            ],"name":"package-after-data"}
            """);
        var first = package.Resources[0];
        var second = package.Resources[1];

        Assert.That(DataPackageValidator.Validate(package).Issues, Is.Empty);
        var contract = package.ToCanonicalContract().RequireValue();
        var firstLocation = (InlineLocation)contract.Endpoints[0].Location;
        var secondLocation = (InlineLocation)contract.Endpoints[1].Location;
        Assert.Multiple(() =>
        {
            Assert.That(package.Name, Is.EqualTo("package-after-data"));
            Assert.That(first.Title, Is.EqualTo("First resource"));
            Assert.That(second.Schema!.Fields.Single().Name, Is.EqualTo("id"));
            Assert.That(first.HasData, Is.True);
            Assert.That(firstLocation.JsonPayload, Is.SameAs(first.InlineJson));
            Assert.That(secondLocation.JsonPayload, Is.SameAs(second.InlineJson));
            Assert.That(first.InlineJson!.IsMaterialized, Is.False);
            Assert.That(second.InlineJson!.IsMaterialized, Is.False);
            Assert.That(package.Resources[2].HasData, Is.False);
        });

        var rows = (IDictionary<string, object?>[])first.Data!;
        Assert.That(rows[1]["city"], Is.EqualTo("Liège"));
        Assert.That(first.Data, Is.SameAs(rows));
        Assert.That(first.InlineJson!.IsMaterialized, Is.True);
        Assert.That(second.InlineJson!.IsMaterialized, Is.False);
        Assert.That(firstLocation.Value, Is.EqualTo(rows));

        rows[0]["data"] = 42;
        var remapped = (InlineLocation)package.ToCanonicalContract().RequireValue().Endpoints[0].Location;
        Assert.That(remapped.Value, Is.EqualTo(rows));
        first.Data = null;
        Assert.That(first.HasData, Is.False);
    }

    [TestCase("""{"resources":[{"data":[{},{"id":}]}]}""")]
    [TestCase("""{"resources":[{"data":[{}]}],"name":}""")]
    [TestCase("""{"resources":[{"data":[{}]}]} {}""")]
    public void Loading_rejects_malformed_JSON(string descriptor)
        => Assert.That(() => Load(descriptor), Throws.TypeOf<JsonSerializationException>());

    private static DataPackage Load(string text)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        return new DataPackageFactory().LoadFromStream(stream);
    }
}
