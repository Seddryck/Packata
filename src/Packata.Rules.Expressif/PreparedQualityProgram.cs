#nullable enable
using Expressif;
using Expressif.Hosting;
using Expressif.Syntax;
using Packata.Core.Contracts;
using Packata.Core.Execution;

namespace Packata.Rules.Expressif;

/// <summary>A prepared, capability-limited Expressif program. Runtime bindings and frames are isolated per run.</summary>
public sealed class PreparedQualityProgram
{
    public const string BackendVersion = "expressif/3.0.0;packata/1";
    private static readonly HashSet<string> AllowedCalls = new(StringComparer.OrdinalIgnoreCase)
    {
        "neutral", "null", "is-null", "not-null", "is-not-null", "true", "false", "positive", "negative", "zero", "one",
        "equal-to", "greater-than", "greater-than-or-equal", "less-than", "less-than-or-equal", "within-interval",
        "add", "subtract", "multiply", "divide", "round", "floor", "ceiling", "absolute", "abs",
        "trim", "lower", "upper", "text-to-lower", "text-to-upper", "length", "text-to-length",
        "starts-with", "ends-with", "contains", "empty", "empty-or-null", "lower-case", "upper-case",
        "count", "sum", "min", "max", "average", "map", "filter", "first", "last", "every", "any"
    };
    private readonly IExpression? _expression;
    private readonly Predication? _predicate;
    private readonly string[] _variables;
    private readonly RecordAccessSyntax[] _fields;
    public QualityProgramKind Kind { get; }

    public PreparedQualityProgram(string program, QualityProgramKind kind)
    {
        Kind = kind;
        var syntax = ExpressionParser.Parse(program);
        var nodes = Walk(syntax).ToArray();
        if (nodes.OfType<FunctionCallSyntax>().Any(call => !AllowedCalls.Contains(call.Name)))
            throw new NotSupportedException("The program contains an operation outside the quality adapter's supported capabilities.");
        _variables = nodes.OfType<VariableSyntax>().Select(v => v.Name).Distinct(StringComparer.Ordinal).ToArray();
        _fields = nodes.OfType<RecordAccessSyntax>().ToArray();
        var environment = ExpressifEnvironment.Default;
        if (kind == QualityProgramKind.Predicate)
        {
            // V3 otherwise defers the Boolean result check until the first input is evaluated.
            var terminalCall = syntax switch
            {
                OpenExpressionSyntax { Pipeline: [.., FunctionCallSyntax call] } => call,
                ClosedExpressionSyntax { Pipeline: [.., FunctionCallSyntax call] } => call,
                _ => null
            };
            if (terminalCall is { } last
                && environment.Catalog.Find(last.Name, last.Arguments.Count)?.Output is "numeric" or "integer" or "text" or "array")
            {
                throw new ArgumentException("A predicate must return a Boolean value.", nameof(program));
            }
            _predicate = environment.CreatePredication(program);
        }
        else
        {
            _expression = environment.CreateExpressionFactory().Create(syntax);
        }
    }

    private static IEnumerable<SyntaxNode> Walk(SyntaxNode node)
    {
        yield return node;
        foreach (var child in node.Children)
            foreach (var descendant in Walk(child)) yield return descendant;
    }

    public Func<object?, object?> Bind(IReadOnlyDictionary<string, QualityValue> bindings, DateTimeOffset observationTime)
    {
        var names = bindings.Keys.ToHashSet(StringComparer.Ordinal);
        if (!names.Add("observationTime")) throw new ArgumentException("observationTime is reserved.");
        if (_variables.Any(name => !names.Contains(name))) throw new IncompleteRuleInputException("MISSING_ARGUMENT");
        var builder = EvaluationContext.CreateBuilder().AddValue("observationTime", observationTime);
        foreach (var (name, value) in bindings) builder.AddValue(name, value.ToObject());
        var runtime = builder.Build();
        if (_predicate is { } predicate)
        {
            var bound = predicate.WithContext(runtime);
            return input => { ValidateFields(input); return bound.Evaluate(input); };
        }
        var expression = _expression!.WithContext(runtime);
        return input => { ValidateFields(input); return expression.Evaluate(input); };
    }

    public void ValidateFields(object? input)
    {
        // Dataset pipelines have internal scopes; their row projection validates input fields as rows are read.
        if (input is not IReadOnlyDictionary<string, object?>) return;
        foreach (var access in _fields)
        {
            object? current = input;
            foreach (var field in access.Fields)
            {
                if (!field.IsNamed || current is not IReadOnlyDictionary<string, object?> record || !record.TryGetValue(field.Name!, out current))
                    throw new IncompleteRuleInputException("MISSING_FIELD");
            }
        }
    }
}
