using Newtonsoft.Json;
using Packata.Core.Storage;

namespace Packata.DataPackage.Serialization.Json;

internal class DataPackageSerializer : IDescriptorSerializer
{
    public DataPackage Deserialize(StreamReader reader, IDocumentContainer container, IStorageProvider provider)
        => Deserialize(JsonDescriptor.Parse(reader.ReadToEnd()), container, provider);

    internal static DataPackage Deserialize(JsonDescriptor descriptor, IDocumentContainer container, IStorageProvider provider)
    {
        var serializer = CreateSerializer(container, provider, descriptor.Payloads);
        using var reader = descriptor.OpenMetadata();
        return serializer.Deserialize<DataPackage>(reader)
            ?? throw new JsonSerializationException("The JSON data is not valid.");
    }

    public T DeserializeDescriptor<T>(StreamReader reader, IDocumentContainer container, IStorageProvider provider)
        where T : class
    {
        var descriptor = JsonDescriptor.Parse(reader.ReadToEnd(), typeof(T) == typeof(Resource));
        var serializer = CreateSerializer(container, provider, descriptor.Payloads);
        using var metadata = descriptor.OpenMetadata();
        if (typeof(T) == typeof(Resource))
            return (T)(object)ResourcesConverter.ReadResource(metadata, serializer, container.BaseUri?.ToString() ?? string.Empty, descriptor.Payloads);
        if (typeof(T) == typeof(TableDialect))
            serializer.Converters.Add(new TableDialectConverter());
        return serializer.Deserialize<T>(metadata)
            ?? throw new JsonSerializationException("The JSON data is not valid.");
    }

    private static JsonSerializer CreateSerializer(IDocumentContainer container, IStorageProvider provider,
        IReadOnlyList<Packata.Core.Contracts.DeferredInlineJson> payloads)
        => new JsonSerializer
        {
            Converters = { new MetadataConverter() },
            ContractResolver = new DataPackagePropertyResolver(container, provider, payloads),
            DateParseHandling = DateParseHandling.None,
            ObjectCreationHandling = ObjectCreationHandling.Replace
        };

    private sealed class MetadataConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(object);
        public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
        {
            var token = JsonDescriptor.Consume<Newtonsoft.Json.Linq.JToken>(reader);
            return token is Newtonsoft.Json.Linq.JValue scalar ? scalar.Value : token;
        }
        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
            => throw new NotSupportedException();
    }
}
