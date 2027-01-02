using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Packata.Core.Contracts;

namespace Packata.DataPackage.Serialization.Json;

internal sealed class ResourcesConverter(string rootPath, IReadOnlyList<DeferredInlineJson> payloads) : JsonConverter
{
    public override bool CanConvert(Type objectType)
        => typeof(List<Resource>).IsAssignableFrom(objectType);

    public override object ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
    {
        var resources = JsonDescriptor.Consume<JArray>(reader);
        var list = new List<Resource>();
        foreach (var resource in resources)
        {
            using var metadata = resource.CreateReader();
            list.Add(ReadResource(metadata, serializer, rootPath, payloads));
        }
        return list;
    }

    internal static Resource ReadResource(JsonReader reader, JsonSerializer serializer, string rootPath,
        IReadOnlyList<DeferredInlineJson> payloads)
    {
        var resource = new Resource(rootPath);
        serializer.Populate(reader, resource);
        // The descriptor scan replaced each non-null resource data value with its payload index.
        if (resource.Data is long index)
            resource.SetInlineJson(payloads[checked((int)index)]);
        return resource;
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        => throw new NotImplementedException();
}
