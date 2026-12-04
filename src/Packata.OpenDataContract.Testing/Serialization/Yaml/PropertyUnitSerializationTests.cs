using System.Text;
using Moq;
using NUnit.Framework;
using Packata.Core.Storage;
using Packata.OpenDataContract.Mapping;
using Packata.OpenDataContract.Serialization.Yaml;

namespace Packata.OpenDataContract.Testing.Serialization.Yaml;

public sealed class PropertyUnitSerializationTests
{
    [TestCase("kW.h")]
    [TestCase("EUR")]
    [TestCase("items per batch")]
    [TestCase("MW")]
    [TestCase("mW")]
    [TestCase("123")]
    [TestCase("")]
    public void SchemaPropertyUnitRoundTrips(string token)
    {
        var serializer = new DataContractSerializer();
        var native = new DataContract
        {
            ApiVersion = "v3.2.0", Kind = "DataContract", Id = "energy", Version = "1.0.0", Status = "draft"
        };
        var dataset = new SchemaObject { Name = "energy" };
        var property = new SchemaProperty { Name = "reading", Unit = token };
        dataset.Properties.Add(property);
        native.Schema.Add(dataset);
        var text = serializer.Serialize(native);
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(text)));
        var roundTrip = serializer.Deserialize(reader, Mock.Of<IDocumentContainer>(), new StorageProvider());
        Assert.That(roundTrip.Schema[0].Properties[0].Unit, Is.EqualTo(token));
        Assert.That(roundTrip.ToCanonicalContract(new() { EnableUcumUnits = true })
            .RequireValue().Assets[0].Schema!.Fields[0].Unit, Is.EqualTo(token));
    }
}
