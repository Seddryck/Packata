using System.Text;
using System.Text.Json;
using YamlDotNet.Core;

namespace Packata.LinkML;

public enum LinkMLSerializationFormat
{
    Yaml,
    Json,
}

public static class LinkMLSerializer
{
    public const string SupportedVersion = "1.11.0";

    public static SchemaDefinition Deserialize(Stream stream, LinkMLSerializationFormat format)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        try
        {
            using var document = format switch
            {
                LinkMLSerializationFormat.Yaml => LinkMLYaml.Read(reader),
                LinkMLSerializationFormat.Json => JsonDocument.Parse(reader.ReadToEnd()),
                _ => throw new ArgumentOutOfRangeException(nameof(format)),
            };
            return new SchemaDefinition(document.RootElement);
        }
        catch (JsonException exception) { throw new LinkMLDocumentException("$", exception.Message, exception); }
        catch (YamlException exception) { throw new LinkMLDocumentException("$", $"YAML at {exception.Start}: {exception.Message}", exception); }
    }

    public static void Serialize(SchemaDefinition schema, Stream stream, LinkMLSerializationFormat format)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        switch (format)
        {
            case LinkMLSerializationFormat.Json:
                using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
                    schema.Document.WriteTo(writer);
                break;
            case LinkMLSerializationFormat.Yaml:
                using (var writer = new StreamWriter(buffer, new UTF8Encoding(false), leaveOpen: true))
                    LinkMLYaml.Write(schema.Document, writer);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(format));
        }
        buffer.Position = 0;
        buffer.CopyTo(stream);
    }

    internal static string PropertyPath(string path, string name)
        => path + "/" + name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    internal static void CheckDuplicates(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                var childPath = PropertyPath(path, property.Name);
                if (!names.Add(property.Name)) throw new LinkMLDocumentException(childPath, "Duplicate property.");
                CheckDuplicates(property.Value, childPath);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var child in element.EnumerateArray()) CheckDuplicates(child, $"{path}/{index++}");
        }
    }
}
