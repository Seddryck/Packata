using System.Text.Json;
using System.Text.Json.Nodes;
using Packata.Core.Contracts;

namespace Packata.LinkML;

public sealed record EffectiveSlot(SlotDefinition Definition, SchemaDefinition Source, IReadOnlyList<string> Provenance)
{
    internal IReadOnlyDictionary<string, SchemaDefinition> PropertySources { get; init; } = new Dictionary<string, SchemaDefinition>();
    public SchemaDefinition SourceOf(string property) => PropertySources.TryGetValue(property, out var source) ? source : Source;
}
public sealed record EffectiveClass(ClassDefinition Definition, SchemaDefinition Source, IReadOnlyDictionary<string, EffectiveSlot> Slots);

public interface ILinkMLImportResolver
{
    SchemaDefinition Load(Uri uri, CancellationToken cancellationToken);
}

public sealed class LinkMLImportPolicyException(string message) : InvalidOperationException(message);

public sealed class LocalLinkMLImportResolver(long maximumBytes = 10 * 1024 * 1024) : ILinkMLImportResolver
{
    public SchemaDefinition Load(Uri uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!uri.IsFile) throw new LinkMLImportPolicyException($"Import policy denies '{uri}'.");
        using var stream = File.OpenRead(uri.LocalPath);
        if (stream.Length > maximumBytes) throw new LinkMLImportPolicyException("Import exceeds size policy.");
        return LinkMLSerializer.Deserialize(stream, uri.LocalPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? LinkMLSerializationFormat.Json : LinkMLSerializationFormat.Yaml);
    }
}

public sealed class LinkMLSchemaView
{
    private readonly Dictionary<string, (ClassDefinition Definition, SchemaDefinition Source)> classes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (SlotDefinition Definition, SchemaDefinition Source)> slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TypeDefinition Definition, SchemaDefinition Source)> types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (EnumDefinition Definition, SchemaDefinition Source)> enums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EffectiveClass> effective = new(StringComparer.Ordinal);
    private readonly List<MappingDiagnostic> diagnostics = [];

    public IReadOnlyDictionary<string, EffectiveClass> Classes => new System.Collections.ObjectModel.ReadOnlyDictionary<string, EffectiveClass>(effective);
    public IReadOnlyList<MappingDiagnostic> Diagnostics => diagnostics.AsReadOnly();
    public bool IsSuccessful => diagnostics.All(d => d.Severity != MappingSeverity.Error);

    public static LinkMLSchemaView Resolve(SchemaDefinition schema, Uri? baseUri = null,
        ILinkMLImportResolver? resolver = null, int maximumDepth = 32, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumDepth);
        var view = new LinkMLSchemaView();
        var visited = new HashSet<Uri>();
        var active = new HashSet<Uri>();
        view.Visit(schema, baseUri, resolver ?? new LocalLinkMLImportResolver(), maximumDepth, visited, active, cancellationToken);
        foreach (var name in view.classes.Keys)
            view.Derive(name, new HashSet<string>(StringComparer.Ordinal), cancellationToken);
        return view;
    }

    public IReadOnlyList<TypeDefinition> TypeChain(string range)
    {
        var result = new List<TypeDefinition>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (types.TryGetValue(range, out var type) && seen.Add(range))
        {
            result.Add(type.Definition);
            if (type.Definition.TypeOf is not { } parent) break;
            range = parent;
        }
        return result.AsReadOnly();
    }

    public EnumDefinition? FindEnum(string name) => enums.TryGetValue(name, out var item) ? item.Definition : null;

    public string? ScalarRange(string range)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (types.TryGetValue(range, out var type) && type.Definition.TypeOf is { } parent)
        {
            if (!seen.Add(range)) return null;
            range = parent;
        }
        return range is "string" or "integer" or "float" or "double" or "decimal" or "boolean" or "date" or "datetime" or "time" or "uri" or "uriorcurie" ? range : null;
    }

    public static string? Expand(string lexical, SchemaDefinition schema)
    {
        var split = lexical.IndexOf(':');
        if (split > 0 && schema.Prefixes.TryGetValue(lexical[..split], out var prefix))
            return prefix.Reference + lexical[(split + 1)..];
        return lexical.StartsWith("https://", StringComparison.Ordinal) || lexical.StartsWith("http://", StringComparison.Ordinal) || lexical.StartsWith("urn:", StringComparison.Ordinal) ? lexical : null;
    }

    private void Visit(SchemaDefinition schema, Uri? uri, ILinkMLImportResolver resolver, int depth,
        HashSet<Uri> visited, HashSet<Uri> active, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (depth == 0) { Error(schema.Path, "LINKML_IMPORT_DEPTH", "Import depth limit exceeded."); return; }
        if (uri is not null)
        {
            if (active.Contains(uri)) { Error(schema.Path, "LINKML_IMPORT_CYCLE", $"Import cycle at '{uri}'."); return; }
            if (!visited.Add(uri)) return;
            active.Add(uri);
        }

        // Earlier imports take precedence over later imports; local declarations override imports.
        foreach (var import in schema.Imports.Reverse())
        {
            token.ThrowIfCancellationRequested();
            VisitImport(schema, uri, import, resolver, depth, visited, active, token);
        }
        var validation = LinkMLValidator.Validate(schema);
        foreach (var diagnostic in validation.Diagnostics.Where(d => d.Severity == MappingSeverity.Error))
            diagnostics.Add(diagnostic with { Message = $"{uri?.AbsoluteUri ?? schema.Id}: {diagnostic.Message}" });
        Add(classes, schema.Classes, schema);
        Add(slots, schema.Slots, schema);
        Add(types, schema.Types, schema);
        Add(enums, schema.Enums, schema);
        if (uri is not null) active.Remove(uri);
    }

    private void VisitImport(SchemaDefinition schema, Uri? uri, string import, ILinkMLImportResolver resolver, int depth,
        HashSet<Uri> visited, HashSet<Uri> active, CancellationToken token)
    {
        try
        {
            if (import == "linkml:types")
            {
                using var stream = typeof(LinkMLSchemaView).Assembly.GetManifestResourceStream("Packata.LinkML.Schema.types.yaml")!;
                Visit(LinkMLSerializer.Deserialize(stream, LinkMLSerializationFormat.Yaml), new Uri("https://w3id.org/linkml/types"),
                    resolver, depth - 1, visited, active, token);
                return;
            }

            var target = ImportLocation(schema, uri, import);
            if (active.Contains(target!)) { Error(schema.Path + "/imports", "LINKML_IMPORT_CYCLE", $"Import cycle at '{target}'."); return; }
            if (!visited.Contains(target!)) Visit(resolver.Load(target!, token), target, resolver, depth - 1, visited, active, token);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or FormatException or UnauthorizedAccessException)
        {
            Error(schema.Path + "/imports", ImportErrorCode(exception), $"{import}: {exception.Message}");
        }
    }

    private static Uri ImportLocation(SchemaDefinition schema, Uri? uri, string import)
    {
        var reference = Expand(import, schema) ?? import;
        if (!reference.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !reference.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && !reference.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            reference += ".yaml";
        if (!Uri.TryCreate(reference, UriKind.Absolute, out var target) && (uri is null || !Uri.TryCreate(uri, reference, out target)))
            throw new InvalidOperationException("A relative import requires an absolute document URI.");
        return target!;
    }

    private static string ImportErrorCode(Exception exception) => exception switch
    {
        LinkMLImportPolicyException => "LINKML_IMPORT_POLICY",
        FileNotFoundException or DirectoryNotFoundException => "LINKML_IMPORT_MISSING",
        _ => "LINKML_IMPORT",
    };

    private void Add<T>(Dictionary<string, (T Definition, SchemaDefinition Source)> target, IReadOnlyDictionary<string, T> declarations, SchemaDefinition source)
        where T : Definition
    {
        foreach (var item in declarations)
        {
            if (target.ContainsKey(item.Key))
                diagnostics.Add(new("LINKML_SHADOWED", MappingSeverity.Warning, item.Value.Path, $"'{item.Key}' overrides an imported declaration."));
            target[item.Key] = (item.Value, source);
        }
    }

    private EffectiveClass? Derive(string name, HashSet<string> active, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (effective.TryGetValue(name, out var result)) return result;
        if (!classes.TryGetValue(name, out var declaration)) { Error("$/classes", "LINKML_CLASS", $"Unknown class '{name}'."); return null; }
        if (!active.Add(name)) { Error(declaration.Definition.Path, "LINKML_INHERITANCE_CYCLE", $"Inheritance cycle at '{name}'."); return null; }
        CheckAdvancedClass(declaration.Definition);
        var members = new Dictionary<string, EffectiveSlot>(StringComparer.Ordinal);
        InheritClassSlots(declaration.Definition, members, active, token);
        ApplyClassSlots(declaration.Definition, members);
        ApplyClassAttributes(declaration.Definition, declaration.Source, members);
        ApplyClassUsage(declaration.Definition, declaration.Source, members);
        active.Remove(name);
        result = new(declaration.Definition, declaration.Source, new System.Collections.ObjectModel.ReadOnlyDictionary<string, EffectiveSlot>(members));
        effective[name] = result;
        CheckRanges(members.Values);
        return result;
    }

    private void CheckAdvancedClass(ClassDefinition definition)
    {
        foreach (var property in new[] { "any_of", "all_of", "none_of", "exactly_one_of", "classification_rules", "rules", "slot_conditions", "union_of", "apply_to", "disjoint_with" })
        {
            if (definition.Property(property).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                Error(definition.Path + "/" + property, "LINKML_CLASS_DERIVATION", "Advanced class derivation is unsupported.");
        }
    }

    private void InheritClassSlots(ClassDefinition definition, Dictionary<string, EffectiveSlot> members, HashSet<string> active, CancellationToken token)
    {
        var parents = (definition.IsA is { } parent ? new[] { parent } : []).Concat(definition.Mixins.Reverse());
        foreach (var ancestor in parents)
        {
            if (Derive(ancestor, active, token) is { } inherited)
            {
                foreach (var member in inherited.Slots)
                    members[member.Key] = members.TryGetValue(member.Key, out var existing) ? Combine(existing, member.Value) : member.Value;
            }
        }
    }

    private void ApplyClassSlots(ClassDefinition definition, Dictionary<string, EffectiveSlot> members)
    {
        foreach (var slotName in definition.Slots)
        {
            if (!slots.TryGetValue(slotName, out var slot)) { Error(definition.Path, "LINKML_SLOT", $"Unknown slot '{slotName}'."); continue; }
            var resolved = MakeSlot(slot.Definition, slot.Source, new HashSet<string>(StringComparer.Ordinal));
            members[slotName] = members.TryGetValue(slotName, out var inherited) ? Combine(resolved, inherited) : resolved;
        }
    }

    private void ApplyClassAttributes(ClassDefinition definition, SchemaDefinition source, Dictionary<string, EffectiveSlot> members)
    {
        foreach (var attribute in definition.Attributes)
        {
            var resolved = MakeSlot(attribute.Value, source, new HashSet<string>(StringComparer.Ordinal));
            members[attribute.Key] = members.TryGetValue(attribute.Key, out var inherited) ? Combine(inherited, resolved) : resolved;
        }
    }

    private void ApplyClassUsage(ClassDefinition definition, SchemaDefinition source, Dictionary<string, EffectiveSlot> members)
    {
        foreach (var usage in definition.SlotUsage)
        {
            if (!members.TryGetValue(usage.Key, out var original)) { Error(usage.Value.Path, "LINKML_USAGE", "Slot usage does not refer to an effective slot."); continue; }
            members[usage.Key] = Combine(original, MakeSlot(usage.Value, source, new HashSet<string>(StringComparer.Ordinal)));
        }
    }

    private void CheckRanges(IEnumerable<EffectiveSlot> members)
    {
        foreach (var member in members)
        {
            var range = member.Definition.Range ?? member.Source.DefaultRange ?? "string";
            if (ScalarRange(range) is null && !classes.ContainsKey(range) && !enums.ContainsKey(range))
                Error(member.Definition.Path, "LINKML_RANGE", $"Unknown or unsupported range '{range}'.");
        }
    }

    private EffectiveSlot MakeSlot(SlotDefinition definition, SchemaDefinition source, HashSet<string> active)
    {
        if (!active.Add(definition.Key!))
        {
            Error(definition.Path, "LINKML_SLOT_CYCLE", "Slot inheritance cycle.");
            return AssertedSlot(definition, source);
        }
        EffectiveSlot? inherited = null;
        var parents = (definition.IsA is { } parent ? new[] { parent } : []).Concat(definition.Mixins.Reverse());
        foreach (var name in parents)
        {
            if (!slots.TryGetValue(name, out var slot))
            {
                Error(definition.Path, "LINKML_SLOT", $"Unknown ancestor slot '{name}'.");
                continue;
            }
            var resolved = MakeSlot(slot.Definition, slot.Source, active);
            inherited = inherited is null ? resolved : Combine(inherited, resolved);
        }
        active.Remove(definition.Key!);
        var asserted = AssertedSlot(definition, source);
        return inherited is null ? asserted : Combine(inherited, asserted);
    }

    private static EffectiveSlot AssertedSlot(SlotDefinition definition, SchemaDefinition source)
    {
        var document = definition.Document.ValueKind == JsonValueKind.Object
            ? (JsonObject)JsonNode.Parse(definition.Document.GetRawText())! : new JsonObject();
        document.Remove("is_a");
        document.Remove("mixins");
        document.Remove("name");
        return new(new SlotDefinition(definition.Key!, JsonSerializer.SerializeToElement(document), definition.Path), source, [definition.Path])
        {
            PropertySources = document.ToDictionary(p => p.Key, _ => source, StringComparer.Ordinal),
        };
    }

    private EffectiveSlot Combine(EffectiveSlot inherited, EffectiveSlot local)
    {
        var document = (JsonObject)JsonNode.Parse(inherited.Definition.Document.GetRawText())!;
        var origins = new Dictionary<string, SchemaDefinition>(inherited.PropertySources, StringComparer.Ordinal);
        foreach (var property in local.Definition.Document.EnumerateObject())
        {
            var next = JsonNode.Parse(property.Value.GetRawText());
            if (next is null) continue;
            if (document[property.Name] is { } previous && !JsonNode.DeepEquals(previous, next)
                && RetainInherited(property.Name, previous, next, origins, local)) continue;
            document[property.Name] = next;
            origins[property.Name] = local.SourceOf(property.Name);
        }
        return new(new SlotDefinition(local.Definition.Key!, JsonSerializer.SerializeToElement(document), local.Definition.Path),
            local.Source, inherited.Provenance.Concat(local.Provenance).Distinct().ToArray())
        { PropertySources = origins };
    }
    private bool RetainInherited(string property, JsonNode previous, JsonNode next, Dictionary<string, SchemaDefinition> origins, EffectiveSlot local)
    {
        if (property is "minimum_value" or "maximum_value" or "minimum_cardinality" or "maximum_cardinality")
            return RetainBound(property, previous, next, local.Definition.Path);
        if (property is "required" or "multivalued" or "identifier" or "inlined" or "inlined_as_list")
            return previous.GetValue<bool>();
        if (property is "range" or "pattern")
        {
            Error(local.Definition.Path, "LINKML_INTERSECTION", $"Cannot establish intersection of distinct {property} constraints.");
            return false;
        }
        if (previous is not JsonArray prior || next is not JsonArray later) return false;
        MergeMappings(property, prior, later, origins, local);
        return true;
    }

    private bool RetainBound(string property, JsonNode previous, JsonNode next, string path)
    {
        if (decimal.TryParse(previous.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var first)
            && decimal.TryParse(next.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var second))
            return property.StartsWith("minimum", StringComparison.Ordinal) ? first >= second : first <= second;
        Error(path, "LINKML_BOUND", $"Cannot intersect inherited {property} constraints.");
        return false;
    }

    private void MergeMappings(string property, JsonArray prior, JsonArray later, Dictionary<string, SchemaDefinition> origins, EffectiveSlot local)
    {
        foreach (var item in later)
            if (!prior.Any(p => JsonNode.DeepEquals(p, item))) prior.Add(item?.DeepClone());
        if (origins.TryGetValue(property, out var previousSource) && previousSource != local.SourceOf(property)
            && property.EndsWith("_mappings", StringComparison.Ordinal))
            Error(local.Definition.Path, "LINKML_MAPPING_CONTEXT", "Mappings inherited from multiple namespace contexts require explicit reconciliation.");
    }
    private void Error(string path, string code, string message) => diagnostics.Add(new(code, MappingSeverity.Error, path, message));
}
