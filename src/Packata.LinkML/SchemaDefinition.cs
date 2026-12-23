using System.Text.Json;

namespace Packata.LinkML;

/// <summary>A read-only declaration retaining its complete asserted document.</summary>
public class Element
{
    internal Element(string? key, JsonElement document, string path)
    {
        if (document.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            throw new LinkMLDocumentException(path, "Expected a declaration object.");
        Key = key;
        Document = document.Clone();
        Path = path;
        if (key is not null && Text("name") is { } name && name != key)
            throw new LinkMLDocumentException(path, $"Declared name '{name}' differs from key '{key}'.");
    }

    public string? Key { get; }
    public string Path { get; }
    public JsonElement Document { get; }
    public string? Name => Text("name") ?? Key;
    public string? Description => Text("description");
    public string? Title => Text("title");
    public IReadOnlyList<string> ExactMappings => Strings("exact_mappings");
    public IReadOnlyList<string> CloseMappings => Strings("close_mappings");
    public IReadOnlyList<string> BroadMappings => Strings("broad_mappings");
    public IReadOnlyList<string> NarrowMappings => Strings("narrow_mappings");
    public IReadOnlyList<string> RelatedMappings => Strings("related_mappings");
    public JsonElement Examples => Property("examples");
    public IReadOnlyDictionary<string, Annotation> Annotations => Declarations("annotations", (k, v, p) => new Annotation(k, v, p));

    public JsonElement Property(string name)
        => Document.ValueKind == JsonValueKind.Object && Document.TryGetProperty(name, out var value) ? value : default;

    public string? Text(string name) => Property(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    public bool? Flag(string name) => Property(name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    public IReadOnlyList<string> Strings(string name)
    {
        var value = Property(name);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return [];
        if (value.ValueKind == JsonValueKind.String) return [value.GetString()!];
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new LinkMLDocumentException(LinkMLSerializer.PropertyPath(Path, name), "Expected a list of strings.");
        return value.EnumerateArray().Select(item => item.GetString()!).ToArray();
    }

    protected IReadOnlyDictionary<string, T> Declarations<T>(string property, Func<string, JsonElement, string, T> factory)
    {
        var declarations = Property(property);
        var path = LinkMLSerializer.PropertyPath(Path, property);
        if (declarations.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return new Dictionary<string, T>();
        if (declarations.ValueKind != JsonValueKind.Object) throw new LinkMLDocumentException(path, "Expected keyed declarations.");
        return declarations.EnumerateObject().ToDictionary(item => item.Name,
            item => factory(item.Name, item.Value, LinkMLSerializer.PropertyPath(path, item.Name)), StringComparer.Ordinal);
    }
}

public class Definition : Element
{
    internal Definition(string key, JsonElement document, string path)
        : base(key, document, path) { }
    public string? IsA => Text("is_a");
    public IReadOnlyList<string> Mixins => Strings("mixins");
}

public sealed class SchemaDefinition : Element
{
    public SchemaDefinition(JsonElement document)
        : base(null, document, "$")
    {
        if (document.ValueKind != JsonValueKind.Object) throw new LinkMLDocumentException("$", "Expected a schema object.");
        LinkMLSerializer.CheckDuplicates(document, "$");
        foreach (var definition in Classes.Values) { _ = definition.Attributes; _ = definition.SlotUsage; _ = definition.UniqueKeys; }
        _ = Slots; _ = Types; _ = Prefixes; _ = Subsets;
        foreach (var definition in Enums.Values) _ = definition.PermissibleValues;
    }

    public string? Id => Text("id");
    public string? Version => Text("version");
    public string? DefaultRange => Text("default_range");
    public string? DefaultPrefix => Text("default_prefix");
    public IReadOnlyList<string> Imports => Strings("imports");
    public IReadOnlyDictionary<string, ClassDefinition> Classes => Declarations("classes", (k, v, p) => new ClassDefinition(k, v, p));
    public IReadOnlyDictionary<string, SlotDefinition> Slots => Declarations("slots", (k, v, p) => new SlotDefinition(k, v, p));
    public IReadOnlyDictionary<string, TypeDefinition> Types => Declarations("types", (k, v, p) => new TypeDefinition(k, v, p));
    public IReadOnlyDictionary<string, EnumDefinition> Enums => Declarations("enums", (k, v, p) => new EnumDefinition(k, v, p));
    public IReadOnlyDictionary<string, Prefix> Prefixes => Declarations("prefixes", (k, v, p) => new Prefix(k, v, p));
    public IReadOnlyDictionary<string, SubsetDefinition> Subsets => Declarations("subsets", (k, v, p) => new SubsetDefinition(k, v, p));
}

public sealed class ClassDefinition(string key, JsonElement document, string path) : Definition(key, document, path)
{
    public string? ClassUri => Text("class_uri");
    public bool? Abstract => Flag("abstract");
    public bool? Mixin => Flag("mixin");
    public IReadOnlyList<string> Slots => Strings("slots");
    public IReadOnlyDictionary<string, SlotDefinition> Attributes => Declarations("attributes", (k, v, p) => new SlotDefinition(k, v, p));
    public IReadOnlyDictionary<string, SlotDefinition> SlotUsage => Declarations("slot_usage", (k, v, p) => new SlotDefinition(k, v, p));
    public IReadOnlyDictionary<string, UniqueKey> UniqueKeys => Declarations("unique_keys", (k, v, p) => new UniqueKey(k, v, p));
}

public sealed class SlotDefinition(string key, JsonElement document, string path) : Definition(key, document, path)
{
    public string? Range => Text("range");
    public string? SlotUri => Text("slot_uri");
    public bool? Required => Flag("required");
    public bool? Multivalued => Flag("multivalued");
    public bool? Identifier => Flag("identifier");
    public bool? Inlined => Flag("inlined");
    public bool? InlinedAsList => Flag("inlined_as_list");
    public string? Pattern => Text("pattern");
    public int? MinimumCardinality => Property("minimum_cardinality") is { ValueKind: JsonValueKind.Number } min && min.TryGetInt32(out var n) ? n : null;
    public int? MaximumCardinality => Property("maximum_cardinality") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var n) ? n : null;
    public UnitOfMeasure? Unit => Property("unit") is { ValueKind: JsonValueKind.Object } unit ? new(unit, Path + "/unit") : null;
}

public sealed class TypeDefinition(string key, JsonElement document, string path) : Definition(key, document, path)
{
    public string? Base => Text("base");
    public string? TypeOf => Text("typeof");
    public string? Representation => Text("repr");
    public string? Uri => Text("uri");
}

public sealed class EnumDefinition(string key, JsonElement document, string path) : Definition(key, document, path)
{
    public IReadOnlyDictionary<string, PermissibleValue> PermissibleValues => Declarations("permissible_values", (k, v, p) => new PermissibleValue(k, v, p));
}

public sealed class PermissibleValue(string key, JsonElement document, string path) : Element(key, document, path)
{
    public string? TextValue => Text("text") ?? Key;
    public string? Meaning => Text("meaning");
}

public sealed class Prefix
{
    internal Prefix(string key, JsonElement document, string path)
    {
        Key = key;
        Document = document.Clone();
        if (document.ValueKind == JsonValueKind.String) Reference = document.GetString();
        else if (document.ValueKind == JsonValueKind.Object && document.TryGetProperty("prefix_reference", out var reference) && reference.ValueKind == JsonValueKind.String)
            Reference = reference.GetString();
        else throw new LinkMLDocumentException(path, "Expected a prefix URI or prefix declaration.");
    }

    public string Key { get; }
    public JsonElement Document { get; }
    public string? Reference { get; }
}
public sealed class SubsetDefinition(string key, JsonElement document, string path) : Definition(key, document, path);
public sealed class UniqueKey(string key, JsonElement document, string path) : Element(key, document, path)
{
    public IReadOnlyList<string> Slots => Strings("unique_key_slots");
}

public sealed class UnitOfMeasure : Element
{
    internal UnitOfMeasure(JsonElement document, string path)
        : base(null, document, path) { }
    public string? UcumCode => Text("ucum_code");
    public string? QuantityKind => Text("has_quantity_kind");
    public string? Symbol => Text("symbol");
}

public sealed class Annotation
{
    internal Annotation(string key, JsonElement document, string path)
    {
        Key = key;
        Document = document.Clone();
        if (document.ValueKind == JsonValueKind.Object && document.TryGetProperty("tag", out var tag)
            && tag.ValueKind == JsonValueKind.String && tag.GetString() != key)
            throw new LinkMLDocumentException(path, "Explicit annotation tag differs from its key.");
    }

    public string Key { get; }
    public JsonElement Document { get; }
    public JsonElement Value => Document.ValueKind == JsonValueKind.Object && Document.TryGetProperty("value", out var value) ? value : Document;
}