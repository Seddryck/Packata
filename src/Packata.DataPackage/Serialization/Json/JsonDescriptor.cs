using System.Text;
using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Packata.Core.Contracts;

namespace Packata.DataPackage.Serialization.Json;

internal sealed record JsonDescriptor(string Metadata, IReadOnlyList<DeferredInlineJson> Payloads)
{
    internal static JsonDescriptor Parse(string text)
    {
        var source = Encoding.UTF8.GetBytes(text);
        // Match the descriptor loader's existing support for comments and trailing commas.
        var reader = new Utf8JsonReader(source, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        var payloads = new List<DeferredInlineJson>();
        StringBuilder? metadata = null;
        var copied = 0;
        try
        {
            reader.Read();
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new JsonSerializationException("The JSON descriptor must be an object.");

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var resources = IsProperty(ref reader, "resources");
                reader.Read();
                if (!resources || reader.TokenType != JsonTokenType.StartArray)
                {
                    reader.Skip();
                    continue;
                }

                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        reader.Skip();
                        continue;
                    }

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        var inline = IsProperty(ref reader, "data");
                        reader.Read();
                        var start = (int)reader.TokenStartIndex;
                        var isNull = reader.TokenType == JsonTokenType.Null;
                        reader.Skip();
                        if (!inline || isNull) continue;

                        // Replace only the payload in the metadata passed to the existing converters.
                        metadata ??= new StringBuilder();
                        metadata.Append(Encoding.UTF8.GetString(source.AsSpan(copied, start - copied)));
                        metadata.Append(payloads.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        copied = (int)reader.BytesConsumed;
                        payloads.Add(new DeferredInlineJson(source, start, copied - start, Materialize));
                    }
                }
            }

            // Force validation of trailing input as well as all of the skipped values.
            reader.Read();
        }
        catch (System.Text.Json.JsonException error)
        {
            throw new JsonSerializationException(error.Message, error);
        }

        metadata?.Append(Encoding.UTF8.GetString(source.AsSpan(copied)));
        return new JsonDescriptor(metadata?.ToString() ?? text, payloads);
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
