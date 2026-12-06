using Packata.Core.Contracts;

namespace Packata.Core.Execution;

/// <summary>Observed column identity and authoritative logical type, when available. No inferred value guarantees.</summary>
public sealed record ObservedColumn(string Name, string? LogicalType = null)
{
    public string? PhysicalType { get; init; }
}

/// <summary>One input's unprojected structure. Null columns mean unavailable evidence, not an empty schema.</summary>
public sealed record DatasetStructure(string AssetId, string Source, IReadOnlyList<ObservedColumn>? Columns,
    string? EndpointId = null, bool TypesAvailable = false, string? DiagnosticCode = null, bool ReadError = false);

/// <summary>Compiles structural comparisons over supplied observations; never opens data or parses descriptors.</summary>
public sealed class StructuralValidationCompiler : IRuleCompiler<DataAsset>
{
    private readonly DatasetStructure[] _observations;

    public StructuralValidationCompiler(IEnumerable<DatasetStructure> observations)
        => _observations = observations.Select(o => o with
        { Columns = o.Columns is null ? null : Array.AsReadOnly(o.Columns.ToArray()) }).ToArray();

    public CompilationResult Compile(DataAsset asset, RuleCompilationContext context)
    {
        if (asset.Schema is not { } schema)
            return Invalid(asset, "SCHEMA_MISSING", "An explicit schema is required for structural validation.");
        if (!ValidSchema(schema))
            return Invalid(asset, "SCHEMA_AMBIGUOUS", "Property identities must be valid and unambiguous.");
        var inputs = _observations.Where(o => o.AssetId == asset.Id && (context.EndpointId is null || context.EndpointId == o.EndpointId)).ToArray();
        if (inputs.Length == 0) inputs = [new(asset.Id, asset.Id, null, context.EndpointId, DiagnosticCode: "STRUCTURE_UNAVAILABLE")];
        var plans = inputs.SelectMany((input, index) => InputPlans(asset, schema, input, index, context)).ToArray();
        return new(Array.AsReadOnly(plans), []);
    }

    /// <summary>Bind original observed names for value evaluation without applying property-set rules again.</summary>
    public static ConstraintInput BindConstraintInput(DataAsset asset, DatasetStructure input, IRuleDataSource? data)
    {
        var observed = (input.Columns ?? []).ToLookup(column => column.Name, StringComparer.Ordinal);
        var fields = asset.Schema?.Fields ?? [];
        var columns = fields.Where(field => observed[PhysicalName(field)].Count() == 1)
            .ToDictionary(field => field.Name, PhysicalName, StringComparer.Ordinal);
        var ambiguous = fields.Where(field => observed[PhysicalName(field)].Skip(1).Any())
            .Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
        return new(asset, input.Source, columns, data, input.EndpointId,
            input.DiagnosticCode ?? (input.Columns is null ? "STRUCTURE_UNAVAILABLE" : null), input.ReadError, ambiguous);
    }

    /// <summary>Reuse declaration and observed-key checks as value-rule prerequisites.</summary>
    public IEnumerable<ConstraintRelationshipPrerequisite> RelationshipPrerequisites(DataAsset asset, DataContract contract)
    {
        var relationships = asset.Schema?.Relationships ?? [];
        var sources = _observations.Where(source => source.AssetId == asset.Id).ToArray();
        for (var index = 0; index < relationships.Count; index++)
            yield return new(asset.Id, index, RelationshipDiagnostic(asset, relationships[index], contract, sources));
    }

    private string? RelationshipDiagnostic(DataAsset asset, DataRelationship relationship, DataContract contract, DatasetStructure[] sources)
    {
        if (sources.Length == 0) return "RELATIONSHIP_SOURCE_UNAVAILABLE";
        foreach (var source in sources)
        {
            try
            {
                var result = Relationship(asset, source, relationship, contract);
                if (!result.Complete) return result.Diagnostics[0].Code;
                if (result.Value?.ToObject() is not true) return "RELATIONSHIP_STRUCTURE_FAILED";
            }
            catch (IOException) { return "RELATIONSHIP_STRUCTURE_UNREADABLE"; }
        }

        return null;
    }

    private static CompilationResult Invalid(DataAsset asset, string code, string message)
        => new([], [new($"structure:{asset.Id}", CompilationFindingKind.Invalid, code, message)]);

    private static bool ValidSchema(DataSchema schema)
    {
        var names = schema.Fields.Select(PhysicalName).ToArray();
        return !names.Any(string.IsNullOrWhiteSpace) && names.Distinct(StringComparer.Ordinal).Count() == names.Length;
    }

    private IEnumerable<IExecutableRule> InputPlans(DataAsset asset, DataSchema schema, DatasetStructure input, int index, RuleCompilationContext context)
    {
        var names = schema.Fields.Select(PhysicalName).ToArray();
        var prefix = $"structure:{asset.Id}:{index}";
        yield return Plan(asset, input, prefix, "propertyPresence", null, () => MatchProperties(schema, names, input));
        if (schema.EnforcePropertyOrder)
            yield return Plan(asset, input, prefix, "enforcePropertyOrder", null, () => MatchOrder(names, input));
        if (input.TypesAvailable)
        {
            foreach (var field in schema.Fields.Where(f => IsPresent(input, f)))
                yield return Plan(asset, input, prefix, "schemaType", field.Name, () => MatchType(field, input));
        }

        for (var relationshipIndex = 0; relationshipIndex < schema.Relationships.Count; relationshipIndex++)
        {
            var relationship = schema.Relationships[relationshipIndex];
            yield return Plan(asset, input, prefix, $"relationship:{relationshipIndex}", null,
                () => Relationship(asset, input, relationship, context.Contract));
        }
    }

    private static IExecutableRule Plan(DataAsset asset, DatasetStructure input, string prefix, string kind, string? field, Func<RuleMeasurement> measure)
    {
        var descriptor = new RuleDescriptor($"{prefix}:{kind}:{field}", null, input.Source,
            RuleCategory.Constraint, new(asset.Id, field is null ? [] : [field]), "packata.structure", "1", input.EndpointId);
        return new MeasuredExecutableRule(descriptor, new(QualityInputScope.Observation),
            new StructuralMeasurement(measure), new ExpectationAssertionPlan([new(ExpectationOperator.Equal, QualityValue.From(true))]));
    }

    private static bool IsPresent(DatasetStructure input, DataField field)
        => input.Columns is null || input.Columns.Any(c => c.Name == PhysicalName(field));
    private static string PhysicalName(DataField field) => field.PhysicalName ?? field.Name;

    private static RuleMeasurement MatchProperties(DataSchema schema, string[] names, DatasetStructure input)
    {
        if (Unavailable(input) is { } missing) return missing;
        var actual = input.Columns!.Select(c => c.Name).ToArray();
        var expectedSet = names.ToHashSet(StringComparer.Ordinal);
        var actualSet = actual.ToHashSet(StringComparer.Ordinal);
        var validNames = actual.Length == actualSet.Count && actual.All(n => !string.IsNullOrWhiteSpace(n));
        var required = schema.Fields.Where(f => f.Required).Select(PhysicalName).ToArray();
        var matches = required.All(actualSet.Contains) && (schema.AllowAdditionalProperties || actualSet.IsSubsetOf(expectedSet))
            && (!NativeSchemaRequirements.RequiresOverlap(schema) || expectedSet.Overlaps(actualSet));
        return Boolean(validNames && matches, actual.Length,
            new("expected", QualityValue.From(names)), new("actual", QualityValue.From(actual)),
            new("missingRequired", QualityValue.From(required.Except(actual, StringComparer.Ordinal).ToArray())),
            new("additional", QualityValue.From(actual.Except(names, StringComparer.Ordinal).ToArray())));
    }

    private static RuleMeasurement MatchOrder(string[] names, DatasetStructure input)
    {
        if (Unavailable(input) is { } missing) return missing;
        var actual = input.Columns!.Select(c => c.Name).ToArray();
        if (actual.Distinct(StringComparer.Ordinal).Count() != actual.Length) return Unknown("AMBIGUOUS_COLUMNS");
        var expected = names.Where(n => actual.Contains(n, StringComparer.Ordinal)).ToArray();
        var present = actual.Where(n => names.Contains(n, StringComparer.Ordinal)).ToArray();
        return Boolean(expected.SequenceEqual(present, StringComparer.Ordinal), actual.Length,
            new("expected", QualityValue.From(expected)), new("actual", QualityValue.From(present)));
    }

    private static RuleMeasurement MatchType(DataField field, DatasetStructure input)
    {
        if (Unavailable(input) is { } missing) return missing;
        var columns = input.Columns!.Where(c => c.Name == PhysicalName(field)).ToArray();
        if (columns.Length != 1) return Unknown("TYPE_COLUMN_UNAVAILABLE");
        var actual = columns[0].LogicalType;
        if (field.Spatial is { Model: SpatialModel.Geometry or SpatialModel.Geography } spatial)
            return MatchSpatialStorage(field, spatial, columns[0]);
        if (!KnownType(actual) || !KnownType(field.LogicalType)) return Unknown("TYPE_UNSUPPORTED");
        return Boolean(TypeFits(actual, field.LogicalType), 1,
            new("expected", QualityValue.From(field.LogicalType)), new("actual", QualityValue.From(actual)));
    }

    private static RuleMeasurement MatchSpatialStorage(DataField field, SpatialDescriptor spatial, ObservedColumn column)
    {
        if (column.LogicalType == field.LogicalType)
            return Boolean(true, 1);
        var actual = column.LogicalType;
        if (actual is null && column.PhysicalType is "BYTE_ARRAY" or "FIXED_LEN_BYTE_ARRAY") actual = "binary";
        if (actual is null) return Unknown("TYPE_UNSUPPORTED");
        var expected = spatial.Encoding switch
        {
            SpatialEncoding.Wkt or SpatialEncoding.Ewkt => "string",
            SpatialEncoding.Wkb or SpatialEncoding.Ewkb => "binary",
            SpatialEncoding.GeoJson => "string",
            _ => null
        };
        return expected is null ? Unknown("SPATIAL_STORAGE_UNSUPPORTED")
            : Boolean(actual == expected, 1, new("expected", QualityValue.From(expected)), new("actual", QualityValue.From(actual)));
    }

    private RuleMeasurement Relationship(DataAsset sourceAsset, DatasetStructure source, DataRelationship relationship, DataContract? contract)
    {
        if (Unavailable(source) is { } missing) return missing;
        if (relationship.Kind != "foreignKey") return Unknown("RELATIONSHIP_UNSUPPORTED");
        var targetAsset = RelationshipTarget(relationship, contract);
        if (targetAsset is null) return Unknown("RELATIONSHIP_DECLARATION_UNRESOLVED");
        var observations = relationship.TargetAsset == source.AssetId ? [source] : _observations.Where(o => o.AssetId == relationship.TargetAsset).ToArray();
        if (observations.Length == 0) return Unknown("RELATIONSHIP_TARGET_UNAVAILABLE");
        foreach (var target in observations)
        {
            if (Unavailable(target) is { } unavailable) return unavailable;
            if (CompareKeys(sourceAsset, targetAsset, source, target, relationship) is { } comparison) return comparison;
        }
        return Boolean(true, observations.Length);
    }

    private static DataAsset? RelationshipTarget(DataRelationship relationship, DataContract? contract)
    {
        var targets = contract?.Assets.Where(a => a.Id == relationship.TargetAsset).ToArray() ?? [];
        if (targets.Length != 1 || targets[0].Schema is null || relationship.Fields.Count == 0
            || relationship.Fields.Count != relationship.TargetFields.Count) return null;
        return targets[0];
    }

    private static RuleMeasurement? CompareKeys(DataAsset fromAsset, DataAsset toAsset, DatasetStructure source,
        DatasetStructure target, DataRelationship relationship)
    {
        for (var index = 0; index < relationship.Fields.Count; index++)
        {
            if (CompareKey(fromAsset, toAsset, source, target, relationship.Fields[index], relationship.TargetFields[index]) is { } comparison)
                return comparison;
        }

        return null;
    }

    private static RuleMeasurement? CompareKey(DataAsset fromAsset, DataAsset toAsset, DatasetStructure source,
        DatasetStructure target, string sourceName, string targetName)
    {
        var from = fromAsset.Schema!.Fields.Where(f => f.Name == sourceName).ToArray();
        var to = toAsset.Schema!.Fields.Where(f => f.Name == targetName).ToArray();
        if (from.Length != 1 || to.Length != 1) return Unknown("RELATIONSHIP_DECLARATION_UNRESOLVED");
        var sourceColumns = source.Columns!.Where(c => c.Name == PhysicalName(from[0])).ToArray();
        var targetColumns = target.Columns!.Where(c => c.Name == PhysicalName(to[0])).ToArray();
        if (sourceColumns.Length != 1 || targetColumns.Length != 1)
        {
            return Boolean(false, 1, new("sourceProperty", QualityValue.From(from[0].Name)), new("targetProperty", QualityValue.From(to[0].Name)),
                new("targetInput", QualityValue.From(target.Source)));
        }

        var sourceType = source.TypesAvailable ? sourceColumns[0].LogicalType : from[0].LogicalType;
        var targetType = target.TypesAvailable ? targetColumns[0].LogicalType : to[0].LogicalType;
        if (!KnownType(sourceType) || !KnownType(targetType)) return Unknown("RELATIONSHIP_TYPE_UNSUPPORTED");
        if (!TypeFits(sourceType, targetType))
            return Boolean(false, 1, new("sourceType", QualityValue.From(sourceType)), new("targetType", QualityValue.From(targetType)));
        return null;
    }

    private static bool KnownType(string? type) => type is "string" or "integer" or "number" or "boolean" or "date" or "time" or "timestamp" or "datetime" or "array" or "object";
    private static bool TypeFits(string? offered, string? accepted) => (offered, accepted) switch
    {
        ("integer", "number") => true,
        ("datetime" or "timestamp", "datetime" or "timestamp") => true,
        _ => offered == accepted
    };
    private static RuleMeasurement? Unavailable(DatasetStructure input)
    {
        if (input.ReadError) throw new IOException("Dataset structure could not be read.");
        return input.Columns is null || input.DiagnosticCode is not null ? Unknown(input.DiagnosticCode ?? "STRUCTURE_UNAVAILABLE") : null;
    }
    private static RuleMeasurement Unknown(string code) => new(null, Complete: false,
        Diagnostics: [new(code, "Structural evidence or a supported declaration is required; no complete result is available.")]);
    private static RuleMeasurement Boolean(bool value, long population, params RuleEvidence[] evidence)
        => new(QualityValue.From(value), Population: population, Evidence: Array.AsReadOnly(evidence));

    private sealed class StructuralMeasurement(Func<RuleMeasurement> measure) : IMeasurementPlan
    {
        public ValueTask<RuleMeasurement> MeasureAsync(RuleExecutionContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(measure());
        }
    }
}
