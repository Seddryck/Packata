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
        var definition = SelectClass(schema, view, className, diagnostics);
        if (definition is null) return new(null, diagnostics);
        var asset = ProjectAsset(definition, view, assetId, diagnostics, strict, cancellationToken);
        return diagnostics.Any(d => d.Severity == InferenceSeverity.Error) ? new(null, diagnostics)
            : new(new DataContract(new(asset.Id), new(Title: asset.Name, Description: asset.Description), [asset], [], new()), diagnostics);
    }

    private static EffectiveClass? SelectClass(SchemaDefinition schema, LinkMLSchemaView view, string? className, List<ContractInferenceDiagnostic> diagnostics)
    {
        var candidates = view.Classes.Values.Where(c => c.Definition.Flag("abstract") != true && c.Definition.Flag("mixin") != true).ToArray();
        var selected = candidates.Where(c => className is null ? schema.Classes.ContainsKey(c.Definition.Key!) : c.Definition.Key == className).ToArray();
        if (selected.Length != 1)
        {
            diagnostics.Add(new("LINKML_SELECTION", InferenceSeverity.Error, "$/classes",
                "Select exactly one concrete class. Candidates: " + string.Join(", ", candidates.Select(c => c.Definition.Key))));
            return null;
        }

        return selected[0];
    }

    private static DataAsset ProjectAsset(EffectiveClass definition, LinkMLSchemaView view, string? assetId,
        List<ContractInferenceDiagnostic> diagnostics, bool strict, CancellationToken cancellationToken)
    {
        var fields = ProjectClass(definition, view, [], diagnostics, strict, cancellationToken);
        var keys = ProjectKeys(definition, fields, diagnostics, strict);
        fields = fields.Select(field => keys.Any(key => key.Count == 1 && key[0] == field.Name)
            ? field with { Constraints = field.Constraints.Append(new DataConstraint("unique", true)).ToArray() } : field).ToArray();
        return new DataAsset(assetId ?? definition.Definition.Key!, definition.Definition.Key!, null,
            definition.Definition.Description, AssetKind.Object, new DataSchema(fields) { UniqueKeys = keys.AsReadOnly() })
        { Semantics = LinkMLSemantics.Read(definition.Definition, definition.Source, "class_uri") };
    }

    private static List<IReadOnlyList<string>> ProjectKeys(EffectiveClass definition, IReadOnlyList<DataField> fields,
        List<ContractInferenceDiagnostic> diagnostics, bool strict)
    {
        var keys = new List<IReadOnlyList<string>>();
        foreach (var key in definition.Definition.UniqueKeys.Values)
        {
            if (key.Slots.Count == 0 || key.Slots.Distinct(StringComparer.Ordinal).Count() != key.Slots.Count ||
                key.Slots.Any(name => !IsKeyField(fields, name)))
            {
                diagnostics.Add(new("LINKML_UNIQUE_KEY", strict ? InferenceSeverity.Error : InferenceSeverity.Warning, key.Path,
                    "Unique-key projection requires distinct, required non-null scalar fields."));
                continue;
            }
            keys.Add(key.Slots);
        }
        foreach (var identifier in definition.Slots.Values.Where(s => s.Definition.Identifier == true))
        {
            if (IsKeyField(fields, identifier.Definition.Key))
            {
                keys.Add([identifier.Definition.Key!]);
            }
            else
            {
                diagnostics.Add(new("LINKML_IDENTIFIER", strict ? InferenceSeverity.Error : InferenceSeverity.Warning, identifier.Definition.Path,
                    "Identifier projection requires a required non-null scalar field."));
            }
        }
        return keys;
    }

    private static bool IsKeyField(IReadOnlyList<DataField> fields, string? name)
        => fields.Any(f => f.Name == name && f.Required && !f.Nullable && f.LogicalType is not ("array" or "object" or "map"));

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
        var (logical, children, domain) = ProjectRange(slot, range, view, active, diagnostics, strict, token, Loss);
        var constraints = ProjectConstraints(slot, range, view, Loss, diagnostics);
        CheckUnsupported(slot, range, view, Loss);
        if (slot.Identifier == true) Loss("Identifier semantics do not automatically establish a relational primary key.", false);
        var field = new DataField(slot.Key!, logical, Required: slot.Required == true, Constraints: constraints,
            Children: children, Description: slot.Description, ValueDomain: domain)
        { Semantics = LinkMLSemantics.Read(effective) };
        field = ProjectMeasurement(field, effective, Loss);
        return ProjectCollection(slot, field, Loss);

        void Loss(string message, bool required = true) => diagnostics.Add(new("LINKML_PROJECTION",
            required && strict ? InferenceSeverity.Error : InferenceSeverity.Warning, slot.Path, message));
    }
    private delegate void ProjectionLoss(string message, bool required = true);

    private static (string? Logical, DataField[] Children, ValueDomain? Domain) ProjectRange(SlotDefinition slot, string range,
        LinkMLSchemaView view, HashSet<string> active, List<ContractInferenceDiagnostic> diagnostics, bool strict, CancellationToken token, ProjectionLoss loss)
    {
        var scalar = view.ScalarRange(range);
        if (view.FindEnum(range) is { } enumeration)
            return ("string", [], ProjectEnum(enumeration, loss));
        if (view.Classes.TryGetValue(range, out var nested))
        {
            if (slot.Flag("inlined") == true && (slot.Multivalued != true || slot.Flag("inlined_as_list") == true))
                return ("object", ProjectClass(nested, view, active, diagnostics, strict, token).ToArray(), null);
            if (slot.Inlined == false)
                return (ProjectReference(nested, range, scalar, view, loss), [], null);
            loss("Class references and keyed inline collections require an explicit supported representation.");
            return (scalar, [], null);
        }
        var logical = scalar switch { "float" or "double" or "decimal" => "number", "uri" or "uriorcurie" => "string", _ => scalar };
        if (logical is null) loss($"Unsupported range '{range}'.");
        return (logical, [], null);
    }

    private static ValueDomain? ProjectEnum(EnumDefinition enumeration, ProjectionLoss loss)
    {
        if (new[] { "code_set", "reachable_from", "include", "minus", "pv_formula", "inherits", "is_a", "mixins", "matches", "values_from" }.Any(name => enumeration.Property(name).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) || enumeration.PermissibleValues.Count == 0)
        {
            loss("Dynamic or unresolved enumeration cannot establish finite membership.");
            return null;
        }
        var entries = enumeration.PermissibleValues.Values.Select(v => new ValueOption(ScalarValue.From(v.TextValue!), label: v.Title, description: v.Description, extensions: v.Meaning is { } meaning ? ExtensionMetadata.For("linkml", new Dictionary<string, object?> { ["meaning"] = meaning }) : null)).ToArray();
        return new ValueDomain(entries, entries.Select(v => v.Value));
    }

    private static string? ProjectReference(EffectiveClass nested, string range, string? scalar, LinkMLSchemaView view, ProjectionLoss loss)
    {
        var identifiers = nested.Slots.Values.Where(s => s.Definition.Identifier == true && s.Definition.Multivalued != true).ToArray();
        if (identifiers.Length != 1)
        {
            loss("Class reference requires exactly one scalar identifier.");
            return scalar;
        }
        var identifier = identifiers[0];
        var identifierRange = identifier.Definition.Range ?? identifier.Source.DefaultRange ?? "string";
        var logical = view.ScalarRange(identifierRange) switch
        {
            "uri" or "uriorcurie" or "string" => "string",
            "integer" => "integer",
            _ => null,
        };
        if (logical is null) loss("Identifier range cannot be represented by this projection.");
        loss($"Reference to {range} is encoded using its identifier; referential integrity is not established.", false);
        return logical;
    }
    private static List<DataConstraint> ProjectConstraints(SlotDefinition slot, string range, LinkMLSchemaView view, ProjectionLoss loss,
        List<ContractInferenceDiagnostic> diagnostics)
    {
        var constraints = new List<DataConstraint>();
        foreach (var (source, target) in new[] { ("minimum_value", "minimum"), ("maximum_value", "maximum"), ("pattern", "pattern") })
        {
            var values = view.TypeChain(range).Select(type => type.Property(source)).Prepend(slot.Property(source))
                .Where(value => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)).ToArray();
            if (values.Length == 1)
            {
                var retained = new List<MappingDiagnostic>();
                DescriptorNumbers.Report(values[0], $"{slot.Path}/{source}", retained, constraint: true);
                diagnostics.AddRange(retained.Select(d => new ContractInferenceDiagnostic(d.Code, InferenceSeverity.Warning, d.SourcePath, d.Message)));
            }
            else if (values.Length > 1 && source != "pattern" && values.Any(v => v.ValueKind != JsonValueKind.Number
                || !DescriptorNumbers.TryDecimal(v.GetRawText(), out _)))
            {
                diagnostics.Add(new("NUM005", InferenceSeverity.Error, $"{slot.Path}/{source}", "Cannot intersect inherited bounds exactly."));
                continue;
            }
            AddProjectedConstraint(constraints, source, target, values, loss);
        }
        return constraints;
    }

    private static void AddProjectedConstraint(List<DataConstraint> constraints, string source, string target, JsonElement[] values, ProjectionLoss loss)
    {
        if (values.Length == 0) return;
        if (values.Length == 1)
        {
            var value = values[0];
            constraints.Add(new(target, value.ValueKind == JsonValueKind.Number
                ? DescriptorNumbers.Read(value) : ScalarValue.From(value).Value));
        }
        else if (source == "pattern")
        {
            var patterns = values.Select(value => value.GetString()).Distinct(StringComparer.Ordinal).ToArray();
            if (patterns.Length != 1) loss("Multiple inherited patterns require unsupported conjunction.");
            else constraints.Add(new(target, patterns[0]));
        }
        else
        {
            constraints.Add(new(target, source == "minimum_value" ? values.Max(value => value.GetDecimal()) : values.Min(value => value.GetDecimal())));
        }
    }

    private static void CheckUnsupported(SlotDefinition slot, string range, LinkMLSchemaView view, ProjectionLoss loss)
    {
        foreach (var type in view.TypeChain(range))
        {
            foreach (var property in new[] { "any_of", "all_of", "none_of", "exactly_one_of", "equals_number", "equals_string", "equals_string_in", "structured_pattern" })
                if (type.Property(property).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) loss($"Unsupported named type constraint '{type.Name}/{property}'.");
        }
        var supported = new HashSet<string>(["name", "description", "title", "range", "required", "multivalued", "inlined", "inlined_as_list",
            "minimum_value", "maximum_value", "pattern", "minimum_cardinality", "maximum_cardinality", "slot_uri", "exact_mappings", "close_mappings",
            "broad_mappings", "narrow_mappings", "related_mappings", "unit", "identifier", "list_elements_unique", "exact_cardinality"], StringComparer.Ordinal);
        if (slot.Document.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in slot.Document.EnumerateObject().Where(p => !supported.Contains(p.Name)))
                loss($"Unsupported slot property '{property.Name}'.");
        }
    }

    private static DataField ProjectMeasurement(DataField field, EffectiveSlot effective, ProjectionLoss loss)
    {
        if (effective.Definition.Property("unit") is { ValueKind: JsonValueKind.Object } unit)
        {
            var ucum = ReadUnitValue(unit, "ucum_code");
            var unitSource = effective.SourceOf("unit");
            var qudtMappings = QudtMappings(unit, unitSource);
            var qudt = qudtMappings.Length == 1 ? qudtMappings[0] : null;
            var quantityKind = ReadUnitValue(unit, "has_quantity_kind") is { } kind ? LinkMLSchemaView.Expand(kind, unitSource) : null;
            if (qudtMappings.Length > 1) loss("Multiple QUDT unit references are ambiguous.");
            if (ucum is null && qudt is null) loss("No supported explicit unit code is available.");
            else field = field with { Measurement = new MeasurementDescriptor(ucum, qudt, quantityKind) };
        }
        return field;
    }

    private static string? ReadUnitValue(JsonElement unit, string key)
        => unit.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static string?[] QudtMappings(JsonElement unit, SchemaDefinition unitSource)
    {
        return unit.TryGetProperty("exact_mappings", out var mappings) && mappings.ValueKind == JsonValueKind.Array
            ? mappings.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => LinkMLSchemaView.Expand(v.GetString()!, unitSource))
                .Where(uri => IsQudtUnit(uri)).Distinct().ToArray() : [];
    }

    private static bool IsQudtUnit(string? reference)
        => Uri.TryCreate(reference, UriKind.Absolute, out var uri) && uri.Host == "qudt.org" && uri.AbsolutePath.StartsWith("/vocab/unit/", StringComparison.Ordinal)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static DataField ProjectCollection(SlotDefinition slot, DataField field, ProjectionLoss loss)
    {
        if (slot.Multivalued != true)
        {
            if (slot.MinimumCardinality > 1 || slot.MaximumCardinality == 0 || slot.Property("exact_cardinality").ValueKind is JsonValueKind.Number) loss("Explicit scalar cardinality needs a supported presence profile.");
            return field;
        }
        var cardinality = new List<DataConstraint>();
        foreach (var (source, target) in new[] { ("minimum_cardinality", "minItems"), ("maximum_cardinality", "maxItems") })
            if (slot.Property(source) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count))
                cardinality.Add(new(target, count));
        ApplyExactCardinality(slot, cardinality, loss);
        if (slot.Flag("list_elements_unique") == true) cardinality.Add(new("uniqueItems", true));
        return new DataField(slot.Key!, "array", Required: field.Required, Description: field.Description,
            Constraints: cardinality, Items: field with { Name = "item", Required = true, Semantics = null })
        { Semantics = field.Semantics };
    }
    private static void ApplyExactCardinality(SlotDefinition slot, List<DataConstraint> cardinality, ProjectionLoss loss)
    {
        if (slot.Property("exact_cardinality") is { ValueKind: JsonValueKind.Number } exact && exact.TryGetInt32(out var countExact))
        {
            if (cardinality.Any(c => (c.Kind == "minItems" && (int)c.Value! > countExact) || (c.Kind == "maxItems" && (int)c.Value! < countExact))) loss("Exact cardinality conflicts with declared bounds.");
            cardinality.RemoveAll(c => c.Kind is "minItems" or "maxItems");
            cardinality.Add(new("minItems", countExact));
            cardinality.Add(new("maxItems", countExact));
        }
    }
}
