using System.Globalization;
using System.Text;
using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Packata.Core.Contracts;

namespace Packata.DataPackage.Serialization.Json;

internal sealed record JsonDescriptor(string Metadata, IReadOnlyList<DeferredInlineJson> Payloads)
{
    internal static JsonDescriptor Parse(string text, bool standaloneResource = false)
    {
        var source = Encoding.UTF8.GetBytes(text);
        // Match the descriptor loader's existing support for comments and trailing commas.
        var reader = new Utf8JsonReader(source, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        var payloadRanges = new List<Range>();
        try
        {
            if (standaloneResource)
            {
                reader.Read();
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new JsonSerializationException("The JSON descriptor must be an object.");
                ReadResource(ref reader, payloadRanges);
            }
            else
            {
                ReadDescriptor(ref reader, payloadRanges);
            }
            // Force validation of trailing input as well as all of the skipped values.
            reader.Read();
        }
        catch (System.Text.Json.JsonException error)
        {
            throw new JsonSerializationException(error.Message, error);
        }

        return payloadRanges.Count == 0 ? new JsonDescriptor(text, []) : BuildMetadata(source, payloadRanges);
    }

    // Json.NET's default floating reader rounds before any field converter runs.
    // Only materialize metadata here. Inline data remains deferred.
    internal JsonReader OpenMetadata()
    {
        using var document = JsonDocument.Parse(Metadata, new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
        });
        return ToToken(document.RootElement).CreateReader();
    }

    internal static T Consume<T>(JsonReader reader)
        where T : JToken
    {
        if (reader is JTokenReader { CurrentToken: T token })
        {
            reader.Skip();
            return token;
        }
        return (T)JToken.Load(reader);
    }

    private static JToken ToToken(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JObject();
                foreach (var property in element.EnumerateObject())
                {
                    if (obj.ContainsKey(property.Name))
                        throw new JsonSerializationException($"Duplicate metadata property '{property.Name}'.");
                    obj.Add(property.Name, ToToken(property.Value));
                }
                return obj;
            case JsonValueKind.Array: return new JArray(element.EnumerateArray().Select(ToToken));
            case JsonValueKind.Number:
                var number = DescriptorNumbers.Read(element);
                return number is JsonElement raw ? new JRaw(raw) : new JValue(number);
            case JsonValueKind.String: return new JValue(element.GetString());
            case JsonValueKind.Null: return JValue.CreateNull();
            default: return new JValue(element.GetBoolean());
        }
    }

    private static void ReadDescriptor(ref Utf8JsonReader reader, List<Range> payloadRanges)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonSerializationException("The JSON descriptor must be an object.");

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var isResources = IsProperty(ref reader, "resources");
            reader.Read();
            if (isResources && reader.TokenType == JsonTokenType.StartArray)
                ReadResources(ref reader, payloadRanges);
            else
                reader.Skip();
        }
    }

    private static void ReadResources(ref Utf8JsonReader reader, List<Range> payloadRanges)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.StartObject)
                ReadResource(ref reader, payloadRanges);
            else
                reader.Skip();
        }
    }

    private static void ReadResource(ref Utf8JsonReader reader, List<Range> payloadRanges)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var isData = IsProperty(ref reader, "data");
            reader.Read();
            var start = (int)reader.TokenStartIndex;
            var hasPayload = isData && reader.TokenType != JsonTokenType.Null;
            reader.Skip();
            if (hasPayload)
                payloadRanges.Add(start..(int)reader.BytesConsumed);
        }
    }

    private static JsonDescriptor BuildMetadata(byte[] source, List<Range> payloadRanges)
    {
        var metadata = new StringBuilder();
        var payloads = new DeferredInlineJson[payloadRanges.Count];
        var copied = 0;
        for (var index = 0; index < payloadRanges.Count; index++)
        {
            var (offset, length) = payloadRanges[index].GetOffsetAndLength(source.Length);
            // Replace only the payload in the metadata passed to the existing converters.
            metadata.Append(Encoding.UTF8.GetString(source.AsSpan(copied, offset - copied)));
            metadata.Append(index.ToString(CultureInfo.InvariantCulture));
            payloads[index] = new DeferredInlineJson(source, offset, length, Materialize);
            copied = offset + length;
        }

        metadata.Append(Encoding.UTF8.GetString(source.AsSpan(copied)));
        return new JsonDescriptor(metadata.ToString(), payloads);
    }

    private static bool IsProperty(ref Utf8JsonReader reader, string name)
        => reader.ValueTextEquals(name) || (reader.GetString()?.Equals(name, StringComparison.OrdinalIgnoreCase) ?? false);

    private static object? Materialize(Stream stream)
    {
        using var text = new StreamReader(stream);
        using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
        return InlineDataNormalizer.Normalize(JToken.ReadFrom(reader));
    }
}
