using System.Text.Json;
using Packata.Core.Contracts;
using Packata.LinkML;

namespace Packata.Application;

public static class LinkMLInference
{
    public static DataContractInferenceResult Infer(SchemaDefinition schema, Uri? baseUri = null, string? className = null,
        string? assetId = null, bool strict = true, CancellationToken cancellationToken = default)
    {
        var diagnostics = new List<ContractInferenceDiagnostic>();
        var validation = LinkMLValidator.Validate(schema);
        diagnostics.AddRange(validation.Diagnostics.Select(d => new ContractInferenceDiagnostic(d.Code,
            Enum.Parse<InferenceSeverity>(d.Severity.ToString()), d.SourcePath, d.Message)));
        if (!validation.IsValid) return new(null, diagnostics);

        var view = LinkMLSchemaView.Resolve(schema, baseUri, cancellationToken: cancellationToken);
        diagnostics.AddRange(view.Diagnostics.Select(d => new ContractInferenceDiagnostic(d.Code,
            Enum.Parse<InferenceSeverity>(d.Severity.ToString()), d.SourcePath, d.Message)));
        if (!view.IsSuccessful) return new(null, diagnostics);
        var candidates = view.Classes.Values.Where(c => c.Definition.Flag("abstract") != true && c.Definition.Flag("mixin") != true).ToArray();
        var selected = candidates.Where(c => className is null ? schema.Classes.ContainsKey(c.Definition.Key!) : c.Definition.Key == className).ToArray();
        if (selected.Length != 1)
        {
            diagnostics.Add(new("LINKML_SELECTION", InferenceSeverity.Error, "$/classes",
                "Select exactly one concrete class. Candidates: " + string.Join(", ", candidates.Select(c => c.Definition.Key))));
            return new(null, diagnostics);
        }

        var definition = selected[0];
        var fields = ProjectClass(definition, view, [], diagnostics, strict, cancellationToken);
        var keys = new List<IReadOnlyList<string>>();
        foreach (var key in definition.Definition.UniqueKeys.Values)
        {
            if (key.Slots.Count == 0 || key.Slots.Distinct(StringComparer.Ordinal).Count() != key.Slots.Count ||
                key.Slots.Any(name => !fields.Any(f => f.Name == name && f.Required && !f.Nullable && f.LogicalType is not ("array" or "object" or "map"))))
            {
                diagnostics.Add(new("LINKML_UNIQUE_KEY", strict ? InferenceSeverity.Error : InferenceSeverity.Warning, key.Path,
                    "Unique-key projection requires distinct, required non-null scalar fields."));
                continue;
            }
            keys.Add(key.Slots);
        }
        foreach (var identifier in definition.Slots.Values.Where(s => s.Definition.Identifier == true))
        {
            if (fields.Any(f => f.Name == identifier.Definition.Key && f.Required && !f.Nullable && f.LogicalType is not ("array" or "object" or "map")))
            {
                keys.Add([identifier.Definition.Key!]);
            }
            else
            {
                diagnostics.Add(new("LINKML_IDENTIFIER", strict ? InferenceSeverity.Error : InferenceSeverity.Warning, identifier.Definition.Path,
                    "Identifier projection requires a required non-null scalar field."));
            }
        }
        fields = fields.Select(field => keys.Any(key => key.Count == 1 && key[0] == field.Name)
            ? field with { Constraints = field.Constraints.Append(new DataConstraint("unique", true)).ToArray() } : field).ToArray();
        var asset = new DataAsset(assetId ?? definition.Definition.Key!, definition.Definition.Key!, null,
            definition.Definition.Description, AssetKind.Object, new DataSchema(fields) { UniqueKeys = keys.AsReadOnly() }) { Semantics = LinkMLSemantics.Read(definition.Definition, definition.Source, "class_uri") };
        return diagnostics.Any(d => d.Severity == InferenceSeverity.Error) ? new(null, diagnostics)
            : new(new DataContract(new(asset.Id), new(Title: asset.Name, Description: asset.Description), [asset], [], new()), diagnostics);
    }

    private static IReadOnlyList<DataField> ProjectClass(EffectiveClass definition, LinkMLSchemaView view, HashSet<string> active,
        List<ContractInferenceDiagnostic> diagnostics, bool strict, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!active.Add(definition.Definition.Key!))
        {
            diagnostics.Add(new("LINKML_RECURSIVE", InferenceSeverity.Error, definition.Definition.Path, "Recursive inline class projection is unsupported."));
            return [];
        }

        var fields = definition.Slots.Values.Select(s => ProjectSlot(s, view, active, diagnostics, strict, token)).ToArray();
        active.Remove(definition.Definition.Key!);
        return fields;
    }

    private static DataField ProjectSlot(EffectiveSlot effective, LinkMLSchemaView view, HashSet<string> active,
        List<ContractInferenceDiagnostic> diagnostics, bool strict, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var slot = effective.Definition;
        var range = slot.Range ?? effective.Source.DefaultRange ?? "string";
        var scalar = view.ScalarRange(range);
        var logical = scalar switch { "float" or "double" or "decimal" => "number", "uri" or "uriorcurie" => "string", _ => scalar };
        var children = Array.Empty<DataField>();
        ValueDomain? domain = null;
        if (view.FindEnum(range) is { } enumeration)
        {
            logical = "string";
            if (new[] { "code_set", "reachable_from", "include", "minus", "pv_formula", "inherits", "is_a", "mixins", "matches", "values_from" }.Any(name => enumeration.Property(name).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) || enumeration.PermissibleValues.Count == 0)
            {
                Loss("Dynamic or unresolved enumeration cannot establish finite membership.");
            }
            else
            {
                var entries = enumeration.PermissibleValues.Values.Select(v => new ValueOption(ScalarValue.From(v.TextValue!), label: v.Title, description: v.Description, extensions: v.Meaning is { } meaning ? ExtensionMetadata.For("linkml", new Dictionary<string, object?> { ["meaning"] = meaning }) : null)).ToArray();
                domain = new ValueDomain(entries, entries.Select(v => v.Value));
            }
        }
        else if (view.Classes.TryGetValue(range, out var nested))
        {
            if (slot.Flag("inlined") == true && (slot.Multivalued != true || slot.Flag("inlined_as_list") == true))
            {
                logical = "object";
                children = ProjectClass(nested, view, active, diagnostics, strict, token).ToArray();
            }
            else if (slot.Inlined == false)
            {
                var identifiers = nested.Slots.Values.Where(s => s.Definition.Identifier == true && s.Definition.Multivalued != true).ToArray();
                if (identifiers.Length != 1)
                {
                    Loss("Class reference requires exactly one scalar identifier.");
                }
                else
                {
                    var identifier = identifiers[0];
                    var identifierRange = identifier.Definition.Range ?? identifier.Source.DefaultRange ?? "string";
                    logical = view.ScalarRange(identifierRange) switch
                    {
                        "uri" or "uriorcurie" or "string" => "string",
                        "integer" => "integer",
                        _ => null,
                    };
                    if (logical is null) Loss("Identifier range cannot be represented by this projection.");
                    Loss($"Reference to {range} is encoded using its identifier; referential integrity is not established.", false);
                }
            }
            else
            {
                Loss("Class references and keyed inline collections require an explicit supported representation.");
            }
        }
        else if (logical is null)
        {
            Loss($"Unsupported range '{range}'.");
        }

        var constraints = new List<DataConstraint>();
        foreach (var (source, target) in new[] { ("minimum_value", "minimum"), ("maximum_value", "maximum"), ("pattern", "pattern") })
        {
            var values = view.TypeChain(range).Select(type => type.Property(source)).Prepend(slot.Property(source))
                .Where(value => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)).ToArray();
            if (values.Length == 0) continue;
            if (values.Length == 1)
            {
                constraints.Add(new(target, ScalarValue.From(values[0]).Value));
            }
            else if (source == "pattern")
            {
                var patterns = values.Select(value => value.GetString()).Distinct(StringComparer.Ordinal).ToArray();
                if (patterns.Length != 1) Loss("Multiple inherited patterns require unsupported conjunction.");
                else constraints.Add(new(target, patterns[0]));
            }
            else if (values.All(value => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _)))
            {
                constraints.Add(new(target, source == "minimum_value" ? values.Max(value => value.GetDecimal()) : values.Min(value => value.GetDecimal())));
            }
            else
            {
                Loss($"Inherited {source} values cannot be intersected.");
            }
        }
        foreach (var type in view.TypeChain(range))
        {
            foreach (var property in new[] { "any_of", "all_of", "none_of", "exactly_one_of", "equals_number", "equals_string", "equals_string_in", "structured_pattern" })
                if (type.Property(property).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) Loss($"Unsupported named type constraint '{type.Name}/{property}'.");
        }
        var supported = new HashSet<string>(["name", "description", "title", "range", "required", "multivalued", "inlined", "inlined_as_list",
            "minimum_value", "maximum_value", "pattern", "minimum_cardinality", "maximum_cardinality", "slot_uri", "exact_mappings", "close_mappings",
            "broad_mappings", "narrow_mappings", "related_mappings", "unit", "identifier", "list_elements_unique", "exact_cardinality"], StringComparer.Ordinal);
        if (slot.Document.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in slot.Document.EnumerateObject().Where(p => !supported.Contains(p.Name)))
                Loss($"Unsupported slot property '{property.Name}'.");
        }

        if (slot.Identifier == true) Loss("Identifier semantics do not automatically establish a relational primary key.", false);
        var field = new DataField(slot.Key!, logical, Required: slot.Required == true, Constraints: constraints,
            Children: children, Description: slot.Description, ValueDomain: domain) { Semantics = LinkMLSemantics.Read(effective) };
        if (slot.Property("unit") is { ValueKind: JsonValueKind.Object } unit)
        {
            string? Read(string key) => unit.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            var ucum = Read("ucum_code");
            var unitSource = effective.SourceOf("unit");
            var qudtMappings = unit.TryGetProperty("exact_mappings", out var mappings) && mappings.ValueKind == JsonValueKind.Array
                ? mappings.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => LinkMLSchemaView.Expand(v.GetString()!, unitSource))
                    .Where(uri => uri?.StartsWith("http://qudt.org/vocab/unit/", StringComparison.Ordinal) == true || uri?.StartsWith("https://qudt.org/vocab/unit/", StringComparison.Ordinal) == true).Distinct().ToArray() : [];
            var qudt = qudtMappings.Length == 1 ? qudtMappings[0] : null;
            var quantityKind = Read("has_quantity_kind") is { } kind ? LinkMLSchemaView.Expand(kind, unitSource) : null;
            if (qudtMappings.Length > 1) Loss("Multiple QUDT unit references are ambiguous.");
            if (ucum is null && qudt is null) Loss("No supported explicit unit code is available.");
            else field = field with { Measurement = new MeasurementDescriptor(ucum, qudt, quantityKind) };
        }
        if (slot.Multivalued != true)
        {
            if (slot.MinimumCardinality > 1 || slot.MaximumCardinality == 0 || slot.Property("exact_cardinality").ValueKind is JsonValueKind.Number) Loss("Explicit scalar cardinality needs a supported presence profile.");
            return field;
        }
        var cardinality = new List<DataConstraint>();
        foreach (var (source, target) in new[] { ("minimum_cardinality", "minItems"), ("maximum_cardinality", "maxItems") })
            if (slot.Property(source) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count))
                cardinality.Add(new(target, count));
        if (slot.Property("exact_cardinality") is { ValueKind: JsonValueKind.Number } exact && exact.TryGetInt32(out var countExact))
        {
            if (cardinality.Any(c => (c.Kind == "minItems" && (int)c.Value! > countExact) || (c.Kind == "maxItems" && (int)c.Value! < countExact))) Loss("Exact cardinality conflicts with declared bounds.");
            cardinality.RemoveAll(c => c.Kind is "minItems" or "maxItems");
            cardinality.Add(new("minItems", countExact));
            cardinality.Add(new("maxItems", countExact));
        }
        if (slot.Flag("list_elements_unique") == true) cardinality.Add(new("uniqueItems", true));
        return new DataField(slot.Key!, "array", Required: field.Required, Description: field.Description,
            Constraints: cardinality, Items: field with { Name = "item", Required = true, Semantics = null }) { Semantics = field.Semantics };

        void Loss(string message, bool required = true) => diagnostics.Add(new("LINKML_PROJECTION",
            required && strict ? InferenceSeverity.Error : InferenceSeverity.Warning, slot.Path, message));
    }
}
