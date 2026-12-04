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
        var resources = JArray.Load(reader);
        var list = new List<Resource>();
        foreach (var resource in resources)
        {
            var obj = new Resource(rootPath);
            using var metadata = resource.CreateReader();
            serializer.Populate(metadata, obj);
            // The descriptor scan replaced each non-null resource data value with its payload index.
            if (obj.Data is long index)
                obj.SetInlineJson(payloads[checked((int)index)]);
            list.Add(obj);
        }
        return list;
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        => throw new NotImplementedException();
}
