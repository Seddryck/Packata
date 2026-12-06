using System.Collections;
using System.Globalization;

namespace Packata.Core.Contracts;

internal static class CompatibilityRules
{
    // Shared domain containment primitives: accepted baseline versus offered candidate.
    internal static CompatibilityClassification CompareTypes(string? accepted, string? offered)
        => KnownType(accepted) && accepted == offered ? CompatibilityClassification.NonBreaking
            : ChangeClassifier.Type(accepted, offered);

    internal static CompatibilityClassification CompareConstraint(string kind, object? accepted, object? offered)
        => ChangeClassifier.Constraint(kind, accepted, offered);

    internal static CompatibilityClassification CompareCapacity(int? accepted, int? offered)
        => accepted is null || offered is null ? CompatibilityClassification.Unknown
            : offered <= accepted ? CompatibilityClassification.NonBreaking : CompatibilityClassification.Breaking;

    internal static CompatibilityClassification CompareBounds(IReadOnlyList<DataConstraint> accepted,
        IReadOnlyList<DataConstraint> offered, bool lower)
        => ChangeClassifier.ClassifyBounds(accepted.ToDictionary(x => x.Kind, x => x.Value, StringComparer.Ordinal),
            offered.ToDictionary(x => x.Kind, x => x.Value, StringComparer.Ordinal),
            lower ? Minimum : Maximum, lower ? ExclusiveMinimum : ExclusiveMaximum, lower);
    private const string Minimum = "minimum";
    private const string Maximum = "maximum";
    private const string ExclusiveMinimum = "exclusiveMinimum";
    private const string ExclusiveMaximum = "exclusiveMaximum";
    private const string Required = "required";

    internal static bool KnownType(string? type) => type is "string" or "integer" or "number" or "boolean"
        or "date" or "time" or "timestamp" or "datetime" or "object" or "array";
    internal static bool KnownConstraint(string kind) => kind is Minimum or Maximum or ExclusiveMinimum
        or ExclusiveMaximum or "minLength" or "maxLength" or "minItems" or "maxItems" or "minProperties"
        or "maxProperties" or "unique" or "uniqueItems" or "primaryKey" or "enum" or "pattern" or Required;

    internal static bool SupportedConstraintValue(DataConstraint constraint) => constraint.Kind switch
    {
        "unique" or "uniqueItems" or "primaryKey" => constraint.Value is bool,
        "enum" or Required => constraint.Value is IEnumerable and not string,
        "pattern" => constraint.Value is string,
        "minLength" or "maxLength" or "minItems" or "maxItems" or "minProperties" or "maxProperties"
            => Number(constraint.Value, out var count) && count >= 0 && count == decimal.Truncate(count),
        _ => KnownConstraint(constraint.Kind) && Number(constraint.Value, out _)
    };

    internal static IEnumerable<CompatibilityFinding> Classify(IContractChange change)
        => new ChangeClassifier(change).Analyze();

    private sealed class ChangeClassifier(IContractChange change)
    {
        private readonly List<CompatibilityFinding> findings = [];

        internal IEnumerable<CompatibilityFinding> Analyze()
        {
            switch (change)
            {
                case DatasetAdded:
                    Add("dataset-added", CompatibilityClassification.NonBreaking, "Additional datasets do not affect existing name-based consumers."); break;
                case DatasetRemoved:
                    Add("dataset-removed", CompatibilityClassification.Breaking, "A dataset available to baseline consumers was removed."); break;
                case PropertyAdded when IsItems(change.Path):
                case PropertyRemoved when IsItems(change.Path):
                    Add("items-shape", CompatibilityClassification.Unknown, "Array item definition changes require semantics not covered by this policy."); break;
                case PropertyAdded:
                    Add("property-added", CompatibilityClassification.NonBreaking, "Additional fields are allowed by the policy's open-record assumption."); break;
                case PropertyRemoved:
                    Add("property-removed", CompatibilityClassification.Breaking, "A field available to baseline consumers was removed."); break;
                case PropertyTypeChanged type:
                    Add("logical-type", Type(type.Previous, type.Current), TypeExplanation(type.Previous, type.Current)); break;
                case PropertyModified property:
                    Field(property.Previous, property.Current); break;
                case DatasetModified dataset:
                    Dataset(dataset);
                    break;
                case ContractMetadataChanged metadata:
                    Metadata(metadata);
                    break;
                case IServerChange:
                    Add("server-access", CompatibilityClassification.PotentiallyBreaking, "Server access or representation changed; operational impact depends on the consumer."); break;
                default:
                    Add("unsupported-change", CompatibilityClassification.Unknown, "Relationship, quality, SLA, or unrecognized change semantics have no supported rule."); break;
            }
            if (findings.Count == 0)
                Add("descriptive-metadata", CompatibilityClassification.NonBreaking, "Only descriptive metadata changed; producer structural guarantees are unchanged.");
            return findings;
        }

        private void Dataset(DatasetModified dataset)
        {
            DatasetMatching(dataset.Previous.Schema, dataset.Current.Schema);
            DatasetAccess(dataset.Previous, dataset.Current);
            DatasetSemantics(dataset.Previous, dataset.Current);
            if (!Equal(dataset.Previous.Schema?.SpatialExtent, dataset.Current.Schema?.SpatialExtent))
            {
                Add("spatial-extent", CompatibilityClassification.Unknown,
                    "The declared dataset coverage changed. Spatial containment is outside this compatibility policy.", "spatialExtent");
            }
        }

        private void DatasetMatching(DataSchema? previous, DataSchema? current)
        {
            if (previous?.AllowAdditionalProperties != current?.AllowAdditionalProperties)
                Add("allow-additional-properties", CompatibilityClassification.Unknown, "Additional-property permission changed; safe containment requires schema policy.");
            if (previous?.EnforcePropertyOrder != current?.EnforcePropertyOrder)
                Add("property-order", CompatibilityClassification.Unknown, "Property ordering changed; containment requires an order policy.");
            if (SchemaPropertyComparison.ClosedSetChanged(previous, current))
                Add("property-set", CompatibilityClassification.Unknown, "Closed property-set declarations changed; the open-record assumption cannot prove compatibility.");
            if (SchemaPropertyComparison.OrderChanged(previous, current))
                Add("property-sequence", CompatibilityClassification.Unknown, "Declared property sequence changed; order containment is unresolved.");
        }

        private void DatasetAccess(DataAsset previous, DataAsset current)
        {
            if (previous.Name != current.Name || previous.PhysicalName != current.PhysicalName
                || previous.Kind != current.Kind || !Equal(previous.EndpointBindings, current.EndpointBindings))
                Add("dataset-access", CompatibilityClassification.PotentiallyBreaking, "Dataset naming, representation, or endpoint bindings changed; consumer access assumptions may be affected.");
        }

        private void DatasetSemantics(DataAsset previous, DataAsset current)
        {
            if (!Equal(previous.Schema?.PrimaryKey, current.Schema?.PrimaryKey)
                || !Equal(previous.Schema?.Extensions, current.Schema?.Extensions)
                || !Equal(previous.Extensions, current.Extensions)
                || (previous.Schema is null) != (current.Schema is null))
                Add("dataset-semantics", CompatibilityClassification.Unknown, "Schema keys, schema availability, or extension semantics require additional policy rules.");
            var measures = (previous.Schema?.Measures ?? []).Join(current.Schema?.Measures ?? [],
                before => before.Name, after => after.Name, (before, after) => (before, after), StringComparer.Ordinal);
            foreach (var (before, after) in measures)
            {
                Unit(before.Unit, after.Unit, change.Path.Append("measures").Append(before.Name), "measure-unit");
            }
        }

        private void Metadata(ContractMetadataChanged metadata)
        {
            if (metadata.Path.Value == "metadata") return;
            if (metadata.Previous is not ContractIdentity previous || metadata.Current is not ContractIdentity current)
            {
                Add("contract-metadata", CompatibilityClassification.Unknown, "Governance or extension metadata may carry semantics this policy cannot classify.");
                return;
            }
            if (previous.Id != current.Id || previous.Name != current.Name)
                Add("contract-identity", CompatibilityClassification.PotentiallyBreaking, "Contract identity changed and may affect consumer discovery.");
        }

        private void Add(string rule, CompatibilityClassification classification, string explanation, string? facet = null, string? key = null)
        {
            var path = facet is null ? change.Path : change.Path.Append(facet);
            findings.Add(new(key is null ? path : path.Append(key), classification, rule, explanation, change));
        }

        private void Field(DataField previous, DataField current)
        {
            Presence(previous, current);
            Representation(previous, current);
            var before = Index(previous.Constraints);
            var after = Index(current.Constraints);
            Bounds(before, after, Minimum, ExclusiveMinimum, true);
            Bounds(before, after, Maximum, ExclusiveMaximum, false);
            Constraints(before, after);
        }

        private void Presence(DataField previous, DataField current)
        {
            if (previous.Required != current.Required)
            {
                Add("requiredness", current.Required ? CompatibilityClassification.NonBreaking : CompatibilityClassification.Breaking,
                    current.Required ? "The candidate guarantees field presence." : "The candidate no longer guarantees field presence.", Required);
            }

            if (previous.Nullable != current.Nullable)
            {
                Add("nullability", current.Nullable ? CompatibilityClassification.Breaking : CompatibilityClassification.NonBreaking,
                    current.Nullable ? "Candidate data may contain nulls that baseline consumers did not accept." : "The candidate strengthens the non-null guarantee.", "nullable");
            }
        }

        private void Representation(DataField previous, DataField current)
        {
            if (previous.Format != current.Format || previous.PhysicalType != current.PhysicalType || previous.PhysicalName != current.PhysicalName
                || !Equal(previous.PhysicalTypeContext, current.PhysicalTypeContext))
                Add("physical-representation", CompatibilityClassification.PotentiallyBreaking, "Format, physical type, or physical name changed; representation-dependent consumers may be affected.");
            Unit(previous.Unit, current.Unit, change.Path, "field-unit");
            if (previous.Map is { } beforeMap && current.Map is { } afterMap)
            {
                NestedUnits(beforeMap.Key, afterMap.Key, change.Path.Append("map").Append("key"));
                NestedUnits(beforeMap.Value, afterMap.Value, change.Path.Append("map").Append("value"));
            }
            if (previous.Spatial?.AxisLayout is { } beforeLayout && current.Spatial?.AxisLayout is { } afterLayout
                && beforeLayout != afterLayout)
            {
                Add("spatial-axis-layout", CompatibilityClassification.Breaking,
                    "The coordinate axes changed. Consumers cannot assume equivalent ordinates.", "spatial", "axisLayout");
            }
            SpatialSubtypes(previous.Spatial, current.Spatial);
            if (!Equal(WithoutSubtypes(previous.Spatial), WithoutSubtypes(current.Spatial)))
                Add("spatial-semantics", CompatibilityClassification.Unknown, "Spatial model, CRS, dimensions, or encoding changed; spatial containment requires a dedicated policy.", "spatial");
            if (!Equal(ComparableExtensions(previous), ComparableExtensions(current)))
                Add("field-extensions", CompatibilityClassification.Unknown, "Source-specific field extensions changed and need a dedicated rule.", "extensions");
        }

        private static ExtensionMetadata ComparableExtensions(DataField field)
        {
            if (!SpatialDeclarations.IsRfc0048Field(field) || !field.Extensions.TryGetNamespace("odcs", out var odcs)
                || odcs.GetValueOrDefault("logicalTypeOptions") is not IReadOnlyDictionary<string, object?> options)
                return field.Extensions;

            var unmodeled = options.Where(pair => !SpatialDeclarations.Rfc0048OptionNames.Contains(pair.Key)).ToDictionary();
            var metadata = odcs.Where(pair => pair.Key != "logicalTypeOptions").ToDictionary();
            if (unmodeled.Count > 0) metadata["logicalTypeOptions"] = unmodeled;
            var namespaces = field.Extensions.Namespaces.Where(name => name != "odcs")
                .ToDictionary(name => name, name => field.Extensions[name], StringComparer.Ordinal);
            if (metadata.Count > 0) namespaces["odcs"] = metadata;
            return new(namespaces);
        }

        private static SpatialDescriptor? WithoutSubtypes(SpatialDescriptor? descriptor)
            => descriptor is null ? null : descriptor with { SubType = null, SubTypes = null };

        private void SpatialSubtypes(SpatialDescriptor? previous, SpatialDescriptor? current)
        {
            if (previous is null || current is null) return;
            var before = previous.AllowedSubtypes.ToHashSet();
            var after = current.AllowedSubtypes.ToHashSet();
            if (before.SetEquals(after)) return;
            if (after.Count > 0 && (before.Count == 0 || !before.IsSubsetOf(after)))
                Add("spatial-subtype-narrowed", CompatibilityClassification.NonBreaking, "Candidate data allows fewer geometry subtypes.", "spatial", "subTypes");
            if (before.Count > 0 && (after.Count == 0 || !after.IsSubsetOf(before)))
                Add("spatial-subtype-widened", CompatibilityClassification.Breaking, "Candidate data may contain geometry subtypes baseline consumers did not accept.", "spatial", "subTypes");
        }

        private void Unit(string? previous, string? current, ContractPath path, string rule)
        {
            if (previous != current)
            {
                findings.Add(new(path.Append("unit"), CompatibilityClassification.Breaking, rule,
                    "The declared unit was added, removed, or changed; consumers cannot assume equivalent values.", change));
            }
        }

        private void NestedUnits(DataField previous, DataField current, ContractPath path)
        {
            Unit(previous.Unit, current.Unit, path, "field-unit");
            foreach (var (before, after) in previous.Children.Join(current.Children,
                before => before.Name, after => after.Name, (before, after) => (before, after), StringComparer.Ordinal))
            {
                NestedUnits(before, after, path.Append("properties").Append(before.Name));
            }
            if (previous.Items is { } beforeItems && current.Items is { } afterItems)
                NestedUnits(beforeItems, afterItems, path.Append("items"));
            if (previous.Map is { } beforeMap && current.Map is { } afterMap)
            {
                NestedUnits(beforeMap.Key, afterMap.Key, path.Append("map").Append("key"));
                NestedUnits(beforeMap.Value, afterMap.Value, path.Append("map").Append("value"));
            }
        }

        private void Constraints(Dictionary<string, object?> before, Dictionary<string, object?> after)
        {
            var kinds = before.Keys.Union(after.Keys, StringComparer.Ordinal)
                .Where(kind => kind is not (Minimum or Maximum or ExclusiveMinimum or ExclusiveMaximum))
                .Order(StringComparer.Ordinal);
            foreach (var kind in kinds)
            {
                before.TryGetValue(kind, out var left);
                after.TryGetValue(kind, out var right);
                if (Equal(left, right)) continue;
                var classification = Constraint(kind, left, right);
                Add("constraint:" + kind, classification, classification switch
                {
                    CompatibilityClassification.NonBreaking => "The candidate preserves or strengthens this producer guarantee.",
                    CompatibilityClassification.Breaking => "The candidate permits data outside the baseline guarantee.",
                    _ => "Constraint implication cannot be established by this policy."
                }, "constraints", kind);
            }
        }

        private void Bounds(Dictionary<string, object?> before, Dictionary<string, object?> after,
            string inclusive, string exclusive, bool lower)
        {
            if (Equal(before.GetValueOrDefault(inclusive), after.GetValueOrDefault(inclusive))
                && Equal(before.GetValueOrDefault(exclusive), after.GetValueOrDefault(exclusive))) return;
            var classification = ClassifyBounds(before, after, inclusive, exclusive, lower);
            Add("constraint:" + inclusive, classification, classification switch
            {
                CompatibilityClassification.NonBreaking => "The candidate preserves or tightens this numeric bound.",
                CompatibilityClassification.Breaking => "The candidate relaxes this numeric bound beyond the baseline guarantee.",
                _ => "Numeric bound implication cannot be established."
            }, "constraints", inclusive);
        }
        internal static CompatibilityClassification ClassifyBounds(Dictionary<string, object?> before, Dictionary<string, object?> after,
            string inclusive, string exclusive, bool lower)
        {
            if (!Bound(before, inclusive, exclusive, lower, out var left, out var leftExclusive)
                || !Bound(after, inclusive, exclusive, lower, out var right, out var rightExclusive))
                return CompatibilityClassification.Unknown;
            if (left is null) return CompatibilityClassification.NonBreaking;
            if (right is null) return CompatibilityClassification.Breaking;
            if (left == right)
                return !leftExclusive || rightExclusive ? CompatibilityClassification.NonBreaking : CompatibilityClassification.Breaking;
            var tighter = lower ? right > left : right < left;
            return tighter ? CompatibilityClassification.NonBreaking : CompatibilityClassification.Breaking;
        }

        private static Dictionary<string, object?> Index(IReadOnlyList<DataConstraint> constraints)
            => constraints.ToDictionary(constraint => NonEmptyKind(constraint.Kind), constraint => constraint.Value, StringComparer.Ordinal);

        private static string NonEmptyKind(string kind)
        {
            ArgumentException.ThrowIfNullOrEmpty(kind);
            return kind;
        }

        internal static CompatibilityClassification Type(string? previous, string? current)
        {
            if (!KnownType(previous) || !KnownType(current)) return CompatibilityClassification.Unknown;
            if (previous == "number" && current == "integer") return CompatibilityClassification.NonBreaking;
            if (previous == "integer" && current == "number") return CompatibilityClassification.Breaking;
            if (previous is "timestamp" or "datetime" && current is "timestamp" or "datetime") return CompatibilityClassification.NonBreaking;
            return CompatibilityClassification.Breaking;
        }

        private static string TypeExplanation(string? previous, string? current) => Type(previous, current) switch
        {
            CompatibilityClassification.NonBreaking => "The candidate type is a subset of the baseline's accepted logical values.",
            CompatibilityClassification.Breaking => "The candidate type permits logical values outside the baseline type.",
            _ => "The logical type implication is unspecified or unsupported."
        };

        internal static CompatibilityClassification Constraint(string kind, object? previous, object? current)
        {
            if (!KnownConstraint(kind)) return CompatibilityClassification.Unknown;
            if (kind is "pattern" or Required) return CompatibilityClassification.Unknown;
            if (kind is "unique" or "uniqueItems" or "primaryKey")
                return BooleanConstraint(previous, current);
            if (kind == "enum")
                return EnumConstraint(previous, current);
            return NumericConstraint(kind, previous, current);
        }

        private static CompatibilityClassification BooleanConstraint(object? previous, object? current)
        {
            if (!Boolean(previous, out var before) || !Boolean(current, out var after)) return CompatibilityClassification.Unknown;
            return before && !after ? CompatibilityClassification.Breaking : CompatibilityClassification.NonBreaking;
        }

        private static CompatibilityClassification EnumConstraint(object? previous, object? current)
        {
            if (current is null) return CompatibilityClassification.Breaking;
            if (current is not IEnumerable values || current is string) return CompatibilityClassification.Unknown;
            if (previous is null) return CompatibilityClassification.NonBreaking;
            if (previous is not IEnumerable baseline || previous is string) return CompatibilityClassification.Unknown;
            var allowed = baseline.Cast<object?>().ToArray();
            return values.Cast<object?>().All(value => allowed.Any(old => EnumValueEqual(old, value)))
                ? CompatibilityClassification.NonBreaking : CompatibilityClassification.Breaking;
        }

        private static bool EnumValueEqual(object? previous, object? current) => Equal(previous, current)
            || (Number(previous, out var left) && Number(current, out var right) && left == right);

        private static CompatibilityClassification NumericConstraint(string kind, object? previous, object? current)
        {
            if (previous is null) return Number(current, out _) ? CompatibilityClassification.NonBreaking : CompatibilityClassification.Unknown;
            if (current is null) return Number(previous, out _) ? CompatibilityClassification.Breaking : CompatibilityClassification.Unknown;
            if (!Number(previous, out var left) || !Number(current, out var right)) return CompatibilityClassification.Unknown;
            var minimum = kind is Minimum or ExclusiveMinimum or "minLength" or "minItems" or "minProperties";
            var tighter = minimum ? right >= left : right <= left;
            return tighter ? CompatibilityClassification.NonBreaking : CompatibilityClassification.Breaking;
        }

        private static bool Boolean(object? value, out bool result)
        {
            result = false;
            if (value is null) return true;
            if (value is bool boolean) { result = boolean; return true; }
            return bool.TryParse(value.ToString(), out result);
        }

        private static bool IsItems(ContractPath path)
        {
            var segments = PathSegments(path);
            // Consume property identifiers as data, including identifiers literally named
            // "items" or "properties". Only traversal segments denote array items.
            var lastWasItems = false;
            for (var index = 2; index < segments.Count;)
            {
                if (segments[index] == "properties" && index + 1 < segments.Count)
                {
                    index += 2;
                    lastWasItems = false;
                }
                else if (segments[index] == "items") { index++; lastWasItems = true; }
                else
                {
                    return false;
                }
            }
            return lastWasItems;
        }

        private static List<string> PathSegments(ContractPath path)
        {
            var segments = new List<string>();
            var segment = new System.Text.StringBuilder();
            var escaped = false;
            foreach (var character in path.Value)
            {
                if (escaped) { segment.Append(character); escaped = false; }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '.') { segments.Add(segment.ToString()); segment.Clear(); }
                else
                {
                    segment.Append(character);
                }
            }
            segments.Add(segment.ToString());
            return segments;
        }

        private static bool Bound(Dictionary<string, object?> constraints, string inclusive, string exclusive, bool lower,
            out decimal? bound, out bool isExclusive)
        {
            bound = null;
            isExclusive = false;
            foreach (var kind in new[] { inclusive, exclusive })
            {
                if (!constraints.TryGetValue(kind, out var value)) continue;
                if (!Number(value, out var number)) return false;
                if (bound is null || IsTighterBound(number, bound.Value, lower) || (number == bound && kind == exclusive))
                {
                    bound = number;
                    isExclusive = kind == exclusive;
                }
            }
            return true;
        }

        private static bool IsTighterBound(decimal candidate, decimal baseline, bool lower)
            => lower ? candidate > baseline : candidate < baseline;

        private static bool Equal(object? left, object? right) => ContractDiffValues.Equal(left, right);
    }

    private static bool Number(object? value, out decimal result)
    {
        result = 0;
        return value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
            && decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
    }
}
