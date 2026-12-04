using Newtonsoft.Json;
using Packata.Core.Storage;

namespace Packata.DataPackage.Serialization.Json;

internal class DataPackageSerializer : IDataPackageSerializer
{
    public DataPackage Deserialize(StreamReader reader, IDocumentContainer container, IStorageProvider provider)
        => Deserialize(JsonDescriptor.Parse(reader.ReadToEnd()), container, provider);

    internal static DataPackage Deserialize(JsonDescriptor descriptor, IDocumentContainer container, IStorageProvider provider)
    {
        var serializer = new JsonSerializer
        {
            ContractResolver = new DataPackagePropertyResolver(container, provider, descriptor.Payloads),
            DateParseHandling = DateParseHandling.None,
            ObjectCreationHandling = ObjectCreationHandling.Replace
        };
        using var reader = new JsonTextReader(new StringReader(descriptor.Metadata));
        return serializer.Deserialize<DataPackage>(reader)
            ?? throw new JsonSerializationException("The JSON data is not valid.");
    }
}
