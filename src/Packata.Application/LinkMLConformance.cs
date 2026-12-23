using Packata.Core.Contracts;
using Packata.LinkML;
using Packata.Measurements;

namespace Packata.Application;

public enum ModelConformanceStatus
{
    Conformant,
    Nonconformant,
    Unknown,
}

public sealed record LinkMLClassBinding(string ClassName, IReadOnlyDictionary<string, string>? Fields = null,
    IReadOnlyList<string>? ProjectedSlots = null);

public sealed record LinkMLConformancePolicy(bool AllowUnitConversion = false);

public sealed record ModelConformanceFinding(string Code, ModelConformanceStatus Status, string ContractPath,
    string ReferencePath, string? ReferenceRevision, string BindingEvidence, string Explanation);

public sealed record LinkMLConformanceReport(string? ModelId, string? ModelRevision, LinkMLConformancePolicy Policy,
    IReadOnlyList<ModelConformanceFinding> Findings, IReadOnlyList<MappingDiagnostic> Diagnostics)
{
    public ModelConformanceStatus Status => Findings.Any(f => f.Status == ModelConformanceStatus.Nonconformant)
        ? ModelConformanceStatus.Nonconformant
        : Findings.Count == 0 || Findings.Any(f => f.Status == ModelConformanceStatus.Unknown)
            || Diagnostics.Any(d => d.Severity == MappingSeverity.Error) ? ModelConformanceStatus.Unknown : ModelConformanceStatus.Conformant;
}

public static class LinkMLConformance
{
    public static LinkMLConformanceReport Evaluate(DataContract contract, SchemaDefinition model, Uri? baseUri = null,
        IReadOnlyDictionary<string, LinkMLClassBinding>? bindings = null, LinkMLConformancePolicy? policy = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(model);
        policy ??= new();
        var findings = new List<ModelConformanceFinding>();
        var diagnostics = LinkMLValidator.Validate(model).Diagnostics.ToList();
        if (diagnostics.Any(d => d.Severity == MappingSeverity.Error)) return Report();
        var view = LinkMLSchemaView.Resolve(model, baseUri, cancellationToken: cancellationToken);
        diagnostics.AddRange(view.Diagnostics);
        if (!view.IsSuccessful) return Report();
        foreach (var supplied in bindings?.Keys ?? [])
        {
            if (!contract.Assets.Any(asset => asset.Id == supplied)) Add("MODEL_ASSET_BINDING", ModelConformanceStatus.Unknown, supplied, model.Path, "unresolved", "Explicit binding refers to an unknown asset.");
        }
        foreach (var asset in contract.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LinkMLClassBinding? binding = null;
            bindings?.TryGetValue(asset.Id, out binding);
            EvaluateAsset(asset, model, baseUri, view, binding, policy, diagnostics, Add, cancellationToken);
        }

        return Report();

        LinkMLConformanceReport Report() => new(model.Id, model.Version, policy!, findings.AsReadOnly(), diagnostics.AsReadOnly());
        void Add(string code, ModelConformanceStatus status, string path, string reference, string evidence, string explanation)
            => findings.Add(new(code, status, path, reference, model.Version, evidence, explanation));
    }

    private static void EvaluateAsset(DataAsset asset, SchemaDefinition model, Uri? baseUri, LinkMLSchemaView view,
        LinkMLClassBinding? binding, LinkMLConformancePolicy policy, List<MappingDiagnostic> diagnostics,
        Action<string, ModelConformanceStatus, string, string, string, string> add, CancellationToken cancellationToken)
    {
        var projection = ResolveProjection(asset, model, baseUri, view, binding, diagnostics, add, cancellationToken);
        if (projection is null) return;
        var (selected, expected) = projection.Value;
        var selection = binding?.ProjectedSlots;
        if (selection is { Count: 0 } || selection?.Any(name => !selected.Slots.ContainsKey(name)) == true)
        {
            add("MODEL_PROFILE", ModelConformanceStatus.Unknown, asset.Id, selected.Definition.Path, "explicit projection", "Projection must select existing slots.");
            return;
        }

        var matchedFields = new HashSet<string>(StringComparer.Ordinal);
        var matchedSlots = new Dictionary<string, string>(StringComparer.Ordinal);
        var relevant = expected.Fields.Where(f => selection is null || selection.Contains(f.Name)).ToArray();
        foreach (var required in relevant)
            CompareSlot(asset, selected, required, binding, selection, matchedFields, matchedSlots, policy, add, cancellationToken);
        CompareKeys(asset, selected, expected, selection, matchedSlots, add);
        ReportUnbound(asset, selected, selection, matchedFields, relevant.Length, add);
    }

    private static (EffectiveClass Class, DataSchema Schema)? ResolveProjection(DataAsset asset, SchemaDefinition model, Uri? baseUri, LinkMLSchemaView view,
        LinkMLClassBinding? binding, List<MappingDiagnostic> diagnostics, Action<string, ModelConformanceStatus, string, string, string, string> add, CancellationToken cancellationToken)
    {
        var candidates = view.Classes.Values.Where(c => binding is not null ? c.Definition.Key == binding.ClassName
            : Matches(asset.Semantics, LinkMLSemantics.Read(c.Definition, c.Source, "class_uri"))).ToArray();
        if (candidates.Length != 1)
        {
            add("MODEL_CLASS_BINDING", ModelConformanceStatus.Unknown, asset.Id, model.Path, "unresolved", "Missing or ambiguous asset-to-class binding.");
            return null;
        }

        var selected = candidates[0];
        var inference = LinkMLInference.Infer(model, baseUri, selected.Definition.Key, asset.Id, strict: true, cancellationToken);
        if (!inference.IsSuccessful)
        {
            diagnostics.AddRange(inference.Diagnostics.Where(d => d.Severity == InferenceSeverity.Error)
                .Select(d => new MappingDiagnostic(d.Code, MappingSeverity.Error, d.SourcePath, d.Message)));
            add("MODEL_PROJECTION", ModelConformanceStatus.Unknown, asset.Id, selected.Definition.Path, "class binding", "The selected class has unsupported projection semantics.");
            return null;
        }

        if (asset.Schema is null)
        {
            add("MODEL_SCHEMA", ModelConformanceStatus.Unknown, asset.Id, selected.Definition.Path, "class binding", "No contract schema is available.");
            return null;
        }

        CheckBinding(asset, selected, binding, add);
        return (selected, inference.Contract.Assets.Single().Schema!);
    }

    private static void CompareSlot(DataAsset asset, EffectiveClass selected, DataField required, LinkMLClassBinding? binding,
        IReadOnlyList<string>? selection, HashSet<string> matchedFields, Dictionary<string, string> matchedSlots,
        LinkMLConformancePolicy policy, Action<string, ModelConformanceStatus, string, string, string, string> add, CancellationToken cancellationToken)
    {
        var slot = selected.Slots[required.Name];
        var fields = BoundFields(asset.Schema!, required, binding);
        var referencePath = slot.Definition.Path;
        if (fields.Length != 1)
        {
            if (fields.Length == 0 && !required.Required && selection is null) return;
            add("MODEL_SLOT_BINDING", fields.Length == 0 ? ModelConformanceStatus.Nonconformant : ModelConformanceStatus.Unknown,
                asset.Id, referencePath, "unresolved", fields.Length == 0 ? "Required slot has no bound contract field." : "Multiple fields bind to this slot.");
            return;
        }

        var offered = fields[0];
        var contractPath = asset.Id + "/" + offered.Name;
        if (!matchedFields.Add(offered.Name))
        {
            add("MODEL_SLOT_BINDING", ModelConformanceStatus.Unknown, contractPath, referencePath, "ambiguous", "A field binds to multiple model slots.");
            return;
        }
        var evidence = binding?.Fields?.ContainsKey(offered.Name) == true ? "explicit field binding" : "shared explicit concept or exact mapping";
        matchedSlots[required.Name] = offered.Name;
        if (slot.Definition.Flag("key") == true)
            add("MODEL_IDENTITY", ModelConformanceStatus.Unknown, contractPath, referencePath, evidence, "Key semantics require explicit identity analysis.");
        offered = ApplyUniqueness(asset.Schema!, offered);
        Compare(offered, required, contractPath, referencePath, evidence, policy, add, cancellationToken);
    }

    private static DataField[] BoundFields(DataSchema schema, DataField required, LinkMLClassBinding? binding)
        => schema.Fields.Where(field => binding?.Fields?.TryGetValue(field.Name, out var slotName) == true
            ? slotName == required.Name : Matches(field.Semantics, required.Semantics)).ToArray();

    private static DataField ApplyUniqueness(DataSchema schema, DataField offered)
    {
        if ((schema.PrimaryKey.Count == 1 && schema.PrimaryKey[0] == offered.Name) || schema.UniqueKeys.Any(k => k.Count == 1 && k[0] == offered.Name))
            return offered with { Constraints = offered.Constraints.Where(c => c.Kind != "unique").Append(new DataConstraint("unique", true)).ToArray() };
        return offered;
    }
    private static void CompareKeys(DataAsset asset, EffectiveClass selected, DataSchema expected, IReadOnlyList<string>? selection,
        Dictionary<string, string> matchedSlots, Action<string, ModelConformanceStatus, string, string, string, string> add)
    {
        foreach (var requiredKey in expected.UniqueKeys.Where(key => selection is null || key.All(selection.Contains)))
        {
            if (requiredKey.Any(name => !matchedSlots.ContainsKey(name)))
            {
                add("MODEL_UNIQUE_KEY", ModelConformanceStatus.Unknown, asset.Id, selected.Definition.Path, "slot bindings", "A key component is unbound.");
                continue;
            }
            var offeredNames = requiredKey.Select(name => matchedSlots[name]).ToHashSet(StringComparer.Ordinal);
            var offeredKeys = OfferedKeys(asset.Schema!);
            var conforms = offeredKeys.Any(key => key.Count > 0 && key.All(offeredNames.Contains));
            add("MODEL_UNIQUE_KEY", conforms ? ModelConformanceStatus.Conformant : ModelConformanceStatus.Nonconformant,
                asset.Id, selected.Definition.Path, "slot bindings", "Contract uniqueness must entail the reference key guarantee.");
        }
    }

    private static void ReportUnbound(DataAsset asset, EffectiveClass selected, IReadOnlyList<string>? selection, HashSet<string> matchedFields,
        int relevantCount, Action<string, ModelConformanceStatus, string, string, string, string> add)
    {
        if (selection is null)
        {
            foreach (var field in asset.Schema!.Fields.Where(f => !matchedFields.Contains(f.Name)))
            {
                add("MODEL_UNBOUND_FIELD", ModelConformanceStatus.Unknown, asset.Id + "/" + field.Name,
                    selected.Definition.Path, "unresolved", "No model slot binding for this field.");
            }
        }

        if (relevantCount == 0)
            add("MODEL_EMPTY", ModelConformanceStatus.Unknown, asset.Id, selected.Definition.Path, "class binding", "No slot requirements were evaluated.");
    }

    private static void CheckBinding(DataAsset asset, EffectiveClass selected, LinkMLClassBinding? binding,
        Action<string, ModelConformanceStatus, string, string, string, string> add)
    {
        if (binding?.Fields is { } declaredFields)
        {
            foreach (var pair in declaredFields.Where(pair => !asset.Schema!.Fields.Any(f => f.Name == pair.Key) || !selected.Slots.ContainsKey(pair.Value)))
                add("MODEL_SLOT_BINDING", ModelConformanceStatus.Unknown, asset.Id + "/" + pair.Key, selected.Definition.Path, "unresolved", "Explicit binding refers to an unknown field or slot.");
        }
    }

    private static IEnumerable<IReadOnlyList<string>> OfferedKeys(DataSchema schema)
        => schema.UniqueKeys.Concat(schema.PrimaryKey.Count == 0 ? [] : new[] { schema.PrimaryKey })
            .Concat(schema.Fields.Where(field => field.Constraints.Any(c => c.Kind == "unique" && c.Value is true))
                .Select(field => (IReadOnlyList<string>)new[] { field.Name }));
    private static bool Matches(SemanticMetadata? source, SemanticMetadata? target)
    {
        if (source is null || target is null) return false;
        // Direct concept equality or one directly declared exact mapping to the other concept.
        return ExplicitConceptMatches(source, target) || ExplicitConceptMatches(target, source);
    }

    private static bool ExplicitConceptMatches(SemanticMetadata source, SemanticMetadata target)
        => source.Concept is { Evidence: SemanticEvidence.Explicit, ExpandedUri: { } uri } && Explicit(target).Contains(uri, StringComparer.Ordinal);

    private static IEnumerable<string> Explicit(SemanticMetadata metadata)
    {
        if (metadata.Concept is { Evidence: SemanticEvidence.Explicit, ExpandedUri: { } concept }) yield return concept;
        foreach (var mapping in metadata.Mappings)
            if (mapping.Relation == SemanticMappingRelation.Exact && mapping.Target is { Evidence: SemanticEvidence.Explicit, ExpandedUri: { } uri }) yield return uri;
    }

    private static void Compare(DataField offered, DataField required, string path, string reference, string evidence,
        LinkMLConformancePolicy policy, Action<string, ModelConformanceStatus, string, string, string, string> add,
        CancellationToken token)
    {
        void Finding(string code, ModelConformanceStatus status, string explanation) => add(code, status, path, reference, evidence, explanation);
        if (required.Children.Count > 0 || required.Items?.Children.Count > 0)
        {
            Finding("MODEL_NESTED", ModelConformanceStatus.Unknown, "Nested semantic field binding must be supplied by a supported nested profile.");
            return;
        }
        if (!offered.IsNullabilityKnown)
            Finding("MODEL_NULLABILITY", ModelConformanceStatus.Unknown, "Contract nullability is unspecified.");

        if (!CompareUnits(offered, required, policy, Finding)) return;

        CompareConstraints(offered, required, Finding, token);
    }

    private static void CompareConstraints(DataField offered, DataField required, Action<string, ModelConformanceStatus, string> finding, CancellationToken token)
    {
        var unresolvedDomain = required.ValueDomain?.AllowedValues is not null && offered.ValueDomain is { AllowedValues: null };
        if (unresolvedDomain)
            finding("MODEL_DOMAIN", ModelConformanceStatus.Unknown, "Offered membership is unresolved.");
        DataContract Single(DataField field) => new(new("model"), new(), [new DataAsset("asset", "asset", null, null,
            AssetKind.Object, new DataSchema([field with { Name = "field", Extensions = ExtensionMetadata.Empty }]))], [], new());
        var comparison = ContractSatisfactionEvaluator.EvaluateSatisfaction(Single(offered), Single(required), SatisfactionPolicy.Default, token);
        if (!comparison.Completed)
        {
            finding("MODEL_CONSTRAINTS", ModelConformanceStatus.Unknown, "Canonical constraint comparison could not complete.");
            return;
        }
        foreach (var item in comparison.Findings.Where(f => IncludedFinding(f.Status, f.ConsumerPath, f.Code, unresolvedDomain, offered.IsNullabilityKnown)))
        {
            finding(item.Code, item.Status switch
            {
                SatisfactionStatus.Satisfied => ModelConformanceStatus.Conformant,
                SatisfactionStatus.Unsatisfied => ModelConformanceStatus.Nonconformant,
                _ => ModelConformanceStatus.Unknown,
            }, item.Explanation);
        }
    }
    private static bool IncludedFinding(SatisfactionStatus status, string path, string code, bool unresolvedDomain, bool nullabilityKnown)
        => status != SatisfactionStatus.Informational && path.Contains("properties", StringComparison.Ordinal)
            && (!unresolvedDomain || code != "SAT120:enum") && (nullabilityKnown || code != "SAT112");
    private static bool CompareUnits(DataField offered, DataField required, LinkMLConformancePolicy policy,
        Action<string, ModelConformanceStatus, string> finding)
    {
        var target = required.Measurement?.Unit ?? required.Unit;
        var actual = offered.Measurement?.Unit ?? offered.Unit;
        if (target is null && required.Measurement?.UnitReference is { } unitReference)
        {
            finding("MODEL_UNIT", offered.Measurement?.UnitReference == unitReference ? ModelConformanceStatus.Conformant : ModelConformanceStatus.Unknown,
                "Unit-reference identity requires a shared explicit reference or a supported unit code.");
        }
        if (target is not null)
        {
            if (actual is null)
            {
                finding("MODEL_UNIT", ModelConformanceStatus.Unknown, "Contract unit evidence is absent.");
            }
            else
            {
                return CompareConversion(offered, required, actual, target, policy, finding);
            }
        }

        return true;
    }
    private static bool CompareConversion(DataField offered, DataField required, string actual, string target,
        LinkMLConformancePolicy policy, Action<string, ModelConformanceStatus, string> finding)
    {
        try
        {
            var conversion = UcumMeasurementService.Bind(offered.Measurement ?? new(actual), required.Measurement ?? new(target));
            CompareQuantityKind(offered, required, finding);
            var compatible = actual == target || policy.AllowUnitConversion;
            finding("MODEL_UNIT", compatible ? ModelConformanceStatus.Conformant : ModelConformanceStatus.Nonconformant,
                actual == target ? "Equal explicit UCUM units." : $"Convertible UCUM units with scale {conversion.Scale}; conversion policy {(policy.AllowUnitConversion ? "enabled" : "disabled")}.");
            if (actual != target && required.Constraints.Any(c => c.Kind is "minimum" or "maximum"))
            {
                finding("MODEL_CONVERTED_BOUNDS", ModelConformanceStatus.Unknown, "Bounds in different units require explicit transformed constraint analysis.");
                return false;
            }
        }
        catch (IncompatibleUnitException exception) { finding("MODEL_UNIT", ModelConformanceStatus.Nonconformant, exception.Message); }
        catch (ArgumentException exception) { finding("MODEL_UNIT", ModelConformanceStatus.Unknown, exception.Message); }
        return true;
    }

    private static void CompareQuantityKind(DataField offered, DataField required, Action<string, ModelConformanceStatus, string> finding)
    {
        if (required.Measurement?.QuantityKind is { } kind && offered.Measurement?.QuantityKind != kind)
            finding("MODEL_QUANTITY_KIND", offered.Measurement?.QuantityKind is null ? ModelConformanceStatus.Unknown : ModelConformanceStatus.Nonconformant, "Contract quantity kind is absent or does not match the model.");
    }
}
