using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using Packata.Core.Contracts;

namespace Packata.Core.Execution;

public enum ScopeOperator { Equals,
    TimestampRange }

public sealed record RuleScope(string Property, ScopeOperator Operator, IReadOnlyDictionary<string, string> Parameters)
{
    internal RuleScope Snapshot() => this with { Parameters = new ReadOnlyDictionary<string, string>(
        Parameters.ToDictionary(StringComparer.Ordinal)) };

    public static IReadOnlyList<string> Roles(ScopeOperator op) => op switch
    {
        ScopeOperator.Equals => ["value"],
        ScopeOperator.TimestampRange => ["start", "end"],
        _ => throw new ArgumentOutOfRangeException(nameof(op))
    };

    public void Validate(DataSchema schema)
    {
        var field = Field(schema);
        var roles = Roles(Operator);
        if (Parameters.Count != roles.Count || roles.Any(role => !Parameters.ContainsKey(role))
            || Parameters.Values.Any(string.IsNullOrWhiteSpace) || Parameters.Values.Distinct(StringComparer.Ordinal).Count() != roles.Count)
            throw new ArgumentException("Scope parameter roles must map to distinct non-empty parameter names.");
        if (Operator == ScopeOperator.TimestampRange && field.LogicalType is not ("timestamp" or "datetime"))
            throw new ArgumentException("A timestamp range requires a timestamp property.");
        if (field.LogicalType is not ("string" or "boolean" or "integer" or "number" or "decimal" or "date" or "time" or "timestamp" or "datetime"))
            throw new ArgumentException("A scope requires a supported scalar property.");
    }

    internal DataField Field(DataSchema schema)
    {
        var matches = schema.Fields.Where(field => field.Name == Property).ToArray();
        return matches.Length == 1 ? matches[0] : throw new ArgumentException("A scope must name exactly one top-level logical property.");
    }
}

public sealed record ScopeSelection(string Name, IReadOnlyDictionary<string, string> Parameters)
{
    public BoundRuleScope Bind(DataContract contract, DataQualityRule rule)
    {
        if (string.IsNullOrWhiteSpace(Name) || !rule.Scopes.TryGetValue(Name, out var scope))
            throw new ScopeSelectionException("A selected rule does not declare the requested scope.");
        var asset = contract.Assets.FirstOrDefault(asset => asset.Id == rule.Target?.AssetId)
            ?? throw new ScopeSelectionException("A scoped rule requires an asset.");
        return Bind(asset, scope);
    }

    /// <summary>Binds a host-declared scope for a rule driven through the shared execution runner.</summary>
    public BoundRuleScope Bind(DataAsset asset, RuleScope scope)
    {
        if (string.IsNullOrWhiteSpace(Name)) throw new ScopeSelectionException("An execution scope requires a name.");
        var schema = asset.Schema ?? throw new ScopeSelectionException("A scoped rule requires a schema.");
        scope.Validate(schema);
        if (Parameters.Count != scope.Parameters.Count || scope.Parameters.Values.Any(name => !Parameters.ContainsKey(name)))
            throw new ScopeSelectionException("Supply exactly the parameters required by each selected rule's scope.");
        var field = scope.Field(schema);
        var parser = new ConstraintValueParser(schema, field);
        if (!parser.Supported) throw new ScopeSelectionException("The selected scope's property format is unsupported.");
        var parsed = scope.Parameters.ToDictionary(pair => pair.Value,
            pair => ParseParameter(Parameters[pair.Value], field, parser), StringComparer.Ordinal);
        var first = parsed[scope.Parameters[scope.Operator == ScopeOperator.Equals ? "value" : "start"]];
        var end = scope.Operator == ScopeOperator.TimestampRange ? parsed[scope.Parameters["end"]] : null;
        if (end is not null && TypedComparison.Compare(first, end) >= 0)
            throw new ScopeSelectionException("A timestamp range requires its start to precede its end.");
        return new(Name, asset.Id, field, scope.Operator, new ReadOnlyDictionary<string, QualityValue>(parsed), first, end, parser);
    }

    private static QualityValue ParseParameter(string raw, DataField field, ConstraintValueParser parser)
    {
        if (field.LogicalType is "timestamp" or "datetime")
        {
            if (DateTimeOffset.TryParseExact(raw,
                ["yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
                return QualityValue.From(timestamp);
        }
        else if (parser.Parse(raw) is { State: ConstraintCellState.Value, Value: { } value })
        {
            return value;
        }
        throw new ScopeSelectionException("A scope parameter value is invalid for its declared property.");
    }
}

public sealed class ScopeSelectionException(string message) : ArgumentException(message);

public sealed class BoundRuleScope
{
    private readonly ConstraintValueParser _parser;

    internal BoundRuleScope(string name, string assetId, DataField field, ScopeOperator op,
        IReadOnlyDictionary<string, QualityValue> parameters, QualityValue first, QualityValue? end, ConstraintValueParser parser)
        => (Name, AssetId, Property, PhysicalColumn, Operator, Parameters, First, End, _parser)
            = (name, assetId, field.Name, field.PhysicalName ?? field.Name, op, parameters, first, end, parser);

    public string Name { get; }
    public string AssetId { get; }
    public string Property { get; }
    public string PhysicalColumn { get; }
    public ScopeOperator Operator { get; }
    public IReadOnlyDictionary<string, QualityValue> Parameters { get; }
    public QualityValue First { get; }
    public QualityValue? End { get; }

    public bool Includes(object? raw)
    {
        var cell = _parser.Parse(raw);
        if (cell.State == ConstraintCellState.Missing) return false;
        if (cell.Value is not { } value) throw new IncompleteRuleInputException("INVALID_SCOPE_VALUE");
        return End is null ? TypedComparison.Equal(value, First)
            : TypedComparison.Compare(value, First) >= 0 && TypedComparison.Compare(value, End) < 0;
    }

    internal RuleExecutionContext Apply(RuleExecutionContext context, IExecutableRule plan)
    {
        if (plan.Descriptor.Target.AssetId != AssetId || plan.Requirements.RequiresGlobalCoverage)
            throw new ScopeSelectionException("The selected rule cannot honor an execution scope.");
        if (plan.Requirements.AcceptsBoundScope) return context with { BoundScope = this };
        if (context.Data is not IScopedRuleDataSource data || context.ConstraintInput is not null
            || context.Value is not null || plan.Requirements.Scope == QualityInputScope.Observation)
            throw new ScopeSelectionException("The selected rule or input cannot honor an execution scope.");
        return context with { Data = new ScopedInput(data, this), BoundScope = this };
    }

    private sealed class ScopedInput(IScopedRuleDataSource data, BoundRuleScope scope) : IRuleDataSource
    {
        public string SnapshotId => data.SnapshotId;
        public bool IsReplayable => data.IsReplayable;
        public bool IsComplete => data.IsComplete;
        public ValueTask<IDataReader> OpenAsync(QualityTarget target, string? endpointId, CancellationToken cancellationToken)
            => target.AssetId == scope.AssetId ? data.OpenScopedAsync(target, endpointId, scope, cancellationToken)
                : data.OpenAsync(target, endpointId, cancellationToken);
    }
}

public interface IScopedRuleDataSource : IRuleDataSource
{
    ValueTask<IDataReader> OpenScopedAsync(QualityTarget target, string? endpointId, BoundRuleScope scope, CancellationToken cancellationToken);
}
