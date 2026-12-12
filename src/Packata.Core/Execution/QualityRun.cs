using Packata.Core.Contracts;

namespace Packata.Core.Execution;

public sealed record QualityFilters
{
    public IReadOnlyList<string> Id { get; init; } = [];
    public IReadOnlyList<string> Asset { get; init; } = [];
    public IReadOnlyList<string> Field { get; init; } = [];
    public IReadOnlyList<string> Type { get; init; } = [];
    public IReadOnlyList<string> Dimension { get; init; } = [];
    public IReadOnlyList<string> Tag { get; init; } = [];

    public void Validate()
    {
        if (Field.Count > 0 && Asset.Count == 0) throw new ArgumentException("--field requires --asset.");
        if (new[] { Id, Asset, Field, Type, Dimension, Tag }.SelectMany(x => x).Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Quality filters require non-empty values.");
    }

    internal bool Matches(DataQualityRule rule) => Match(Id, rule.SourceId) && Match(Asset, rule.Target?.AssetId)
        && Match(Field, rule.Target is null ? null : string.Join('.', rule.Target.FieldPath))
        && Match(Type, rule.Kind) && Match(Dimension, rule.Metadata.Dimension)
        && (Tag.Count == 0 || rule.Metadata.Tags.Any(tag => Tag.Contains(tag, StringComparer.Ordinal)));
    private static bool Match(IReadOnlyList<string> filter, string? value) => filter.Count == 0 || filter.Contains(value, StringComparer.Ordinal);
}

public sealed record QualityRuntime(string Name, string Version);
public sealed record QualityEngineInfo(string Id, string Version, IReadOnlyList<string> Types, QualityRuntime? Runtime = null);

/// <summary>An engine owns interpretation, compilation and individual verdicts; the runner owns orchestration.</summary>
public sealed record QualityEngine(QualityEngineInfo Info, IRuleCompiler<DataQualityRule> Compiler);
public enum QualityPlanStatus { Planned,
    NeedsInput,
    Unsupported,
    Invalid }

public sealed record QualityPlanResult(DataQualityRule Rule, QualityPlanStatus Status, string? EngineId,
    string? Message, IReadOnlyList<CompilationFinding> Diagnostics);

public sealed record QualityRunResult(DataQualityRule Rule, RuleOutcome Outcome, RuleResult? Execution, string? Message, string? EngineId)
{
    public BoundRuleScope? Scope { get; init; }
    public ExecutionDecision? Decision { get; init; }
}
public sealed record QualityRunReport(string Id, DateTimeOffset StartedAt, DateTimeOffset FinishedAt, TimeSpan Duration,
    IReadOnlyList<QualityRunResult> Results, IReadOnlyList<QualityEngineInfo> Engines)
{
    public RuleOutcome Outcome => Results.Any(r => r.Outcome is RuleOutcome.Error or RuleOutcome.Inconclusive) ? RuleOutcome.Error
        : Results.Any(r => r.Outcome == RuleOutcome.Failed) ? RuleOutcome.Failed
        : Results.Any(r => r.Outcome == RuleOutcome.Warn) ? RuleOutcome.Warn
        : Results.Any(r => r.Outcome == RuleOutcome.Passed) ? RuleOutcome.Passed : RuleOutcome.Skipped;
    public ExecutionDecision? Decision { get; init; }
    public string? WorkId { get; init; }

    public int ExitCode => Decision is null ? LegacyExitCode
        : Results.Any(IsExecutionError) ? 2 : Decision.Outcome == DecisionOutcome.Reject ? 1 : 0;

    private int LegacyExitCode => Outcome switch { RuleOutcome.Passed or RuleOutcome.Warn => 0, RuleOutcome.Failed => 1, _ => 2 };

    private static bool IsExecutionError(QualityRunResult result) => result.Execution?.Outcome == RuleOutcome.Error
        || (result.Outcome == RuleOutcome.Error && (result.Execution is null || result.Decision is null));

    public QualityRunReport WithDecisionPolicy(IDecisionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var evidence = Array.AsReadOnly(Results.Select(DecisionPolicies.Evidence).ToArray());
        var decision = DecisionPolicies.Decide(policy, new(evidence), WorkId);
        return this with { Decision = decision, Results = Array.AsReadOnly(Results.Select(result => result with { Decision = decision }).ToArray()) };
    }

    internal QualityRunReport ApplyDefaultPolicies()
    {
        if (Results.All(result => result.Rule.DecisionPolicy is null)) return this;
        var results = Results.Select((result, index) =>
        {
            var policy = DecisionPolicies.Find(result.Rule.DecisionPolicy);
            return policy is null ? result : result with
            {
                Decision = DecisionPolicies.Decide(policy, new([DecisionPolicies.Evidence(result, index)]), WorkId)
            };
        }).ToArray();
        var decisions = results.Select((result, index) => result.Decision ?? LegacyDecision(result, index)).ToArray();
        var identifiers = decisions.Select(decision => decision.Policy).Distinct(StringComparer.Ordinal).ToArray();
        return this with
        {
            Results = Array.AsReadOnly(results),
            Decision = new(identifiers.Length == 1 ? identifiers[0] : null, decisions.Max(decision => decision.Outcome),
                Array.AsReadOnly(decisions.SelectMany(decision => decision.Reasons).ToArray())) { WorkId = WorkId }
        };
    }

    public ExecutionDecision? DecisionForResult(int index) => Decision is null ? null
        : Results[index].Decision ?? LegacyDecision(Results[index], index);

    private static ExecutionDecision LegacyDecision(QualityRunResult result, int index) => result.Outcome switch
    {
        RuleOutcome.Failed => new(null, DecisionOutcome.Reject, [new("rule-violation", index)]),
        RuleOutcome.Error or RuleOutcome.Inconclusive => new(null, DecisionOutcome.Reject, [new("required-evaluation-failed", index)]),
        RuleOutcome.Warn => new(null, DecisionOutcome.Warn, [new("rule-warning", index)]),
        _ => new(null, DecisionOutcome.Accept, [])
    };
}

public sealed class QualityRun
{
    private readonly QualityEngine[] _engines;
    public QualityRun(IEnumerable<QualityEngine> engines)
    {
        _engines = engines.ToArray();
        if (_engines.Select(e => e.Info.Id).Distinct(StringComparer.Ordinal).Count() != _engines.Length
            || _engines.SelectMany(e => e.Info.Types).GroupBy(t => t, StringComparer.Ordinal).Any(g => g.Count() > 1))
            throw new ArgumentException("Engine IDs must be unique and each rule type must map to at most one engine.");
    }

    public static IReadOnlyList<DataQualityRule> Select(DataContract contract, QualityFilters filters)
    {
        filters.Validate();
        var rules = contract.Assets.SelectMany(asset => asset.QualityRules.Concat(Fields(asset.Schema?.Fields ?? [])))
            .Where(filters.Matches).Select(r => r.Snapshot()).ToArray();
        if (rules.Length == 0) throw new ArgumentException("No quality rules match the supplied filters.");
        return Array.AsReadOnly(rules);
    }

    /// <summary>Compiles selected declarations without creating an execution context or invoking a rule.</summary>
    public IReadOnlyList<QualityPlanResult> Plan(DataContract contract, IReadOnlyList<DataQualityRule> selected,
        CancellationToken cancellationToken = default)
    {
        var results = new List<QualityPlanResult>(selected.Count);
        foreach (var rule in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var engine = FindEngine(rule);
            try { results.Add(CompileRule(rule, contract, engine).Result); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                results.Add(new(rule, QualityPlanStatus.Invalid, engine?.Info.Id,
                    "Rule compilation failed. Check the rule configuration and bindings.", []));
            }
        }
        return results.AsReadOnly();
    }

    public async Task<QualityRunReport> ExecuteAsync(DataContract contract, QualityFilters filters,
        Func<DataQualityRule, RuleExecutionContext> contextFactory, CancellationToken cancellationToken = default,
        TimeProvider? clock = null, DateTimeOffset? startedAt = null, long? startTimestamp = null, ScopeSelection? scope = null, IDecisionPolicy? decisionPolicy = null, string? workId = null)
    {
        clock ??= TimeProvider.System;
        var start = startedAt ?? clock.GetUtcNow();
        var timestamp = startTimestamp ?? clock.GetTimestamp();
        var selected = Select(contract, filters);
        if (selected.Any(rule => rule.DecisionPolicy is { } name && DecisionPolicies.Find(name) is null))
            throw new ArgumentException("A selected rule declares an unknown decision policy.");
        // Bind all requested parameters before compiling or evaluating the first rule.
        var bound = scope is null ? [] : selected.Select(rule => scope.Bind(contract, rule)).ToArray();
        var results = new List<QualityRunResult>();
        var participating = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < selected.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ruleScope = scope is null ? null : bound[index];
            var result = await ExecuteRuleAsync(selected[index], contract, contextFactory, participating, clock, cancellationToken, ruleScope)
                .ConfigureAwait(false);
            results.Add(result with { Scope = ruleScope });
        }
        var report = new QualityRunReport(Guid.NewGuid().ToString(), start, clock.GetUtcNow(), clock.GetElapsedTime(timestamp),
            results.AsReadOnly(), ParticipatingEngines(participating, results)) { WorkId = workId };
        return decisionPolicy is null ? report.ApplyDefaultPolicies() : report.WithDecisionPolicy(decisionPolicy);
    }

    private static IEnumerable<DataQualityRule> Fields(IEnumerable<DataField> fields)
    {
        foreach (var field in fields)
        {
            foreach (var rule in field.QualityRules) yield return rule;
            foreach (var rule in Fields(field.Children)) yield return rule;
            if (field.Items is { } items)
                foreach (var rule in Fields([items])) yield return rule;
        }
    }

    private IReadOnlyList<QualityEngineInfo> ParticipatingEngines(HashSet<string> participating, IReadOnlyList<QualityRunResult> results)
        => Array.AsReadOnly(_engines.Where(e => participating.Contains(e.Info.Id)).Select(e => e.Info with
        {
            Types = e.Info.Types.Where(t => results.Any(r => r.EngineId == e.Info.Id && r.Rule.Kind == t)).ToArray()
        }).ToArray());

    private async Task<QualityRunResult> ExecuteRuleAsync(DataQualityRule rule, DataContract contract,
        Func<DataQualityRule, RuleExecutionContext> contextFactory, HashSet<string> participating,
        TimeProvider clock, CancellationToken cancellationToken, BoundRuleScope? scope)
    {
        var engine = FindEngine(rule);
        if (engine is not null) participating.Add(engine.Info.Id);
        try
        {
            var context = engine is null ? null : contextFactory(rule);
            var (planning, plan) = CompileRule(rule, contract, engine);
            return plan is null ? UnavailablePlan(planning, scope)
                : await RunPlanAsync(plan, rule, planning.EngineId, context!, scope, clock, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (ScopeSelectionException exception)
        {
            return new(rule, RuleOutcome.Error, null, exception.Message, engine?.Info.Id);
        }
        catch (Exception)
        {
            // Compiler and binding exceptions may contain program text, raw records or secrets.
            return new(rule, RuleOutcome.Error, null, "Rule compilation, binding or execution failed.", engine?.Info.Id);
        }
    }

    private static QualityRunResult UnavailablePlan(QualityPlanResult planning, BoundRuleScope? scope)
    {
        if (scope is not null)
            return new(planning.Rule, RuleOutcome.Error, null, "The selected rule cannot honor an execution scope.", planning.EngineId);
        return new(planning.Rule, planning.Status == QualityPlanStatus.Unsupported ? RuleOutcome.Skipped : RuleOutcome.Error,
            null, planning.Status == QualityPlanStatus.NeedsInput ? "The rule configuration or required binding is invalid." : planning.Message,
            planning.EngineId);
    }

    private static async Task<QualityRunResult> RunPlanAsync(IExecutableRule plan, DataQualityRule rule, string? engineId,
        RuleExecutionContext context, BoundRuleScope? scope, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (scope is not null) context = scope.Apply(context, plan);
        var (execution, failed) = await AttemptAsync(plan, context, clock, cancellationToken).ConfigureAwait(false);
        var outcome = NormalizeOutcome(execution);
        var message = failed ? "Rule compilation, binding or execution failed." : Message(outcome);
        return new(rule, outcome, execution with { Scope = scope }, message, engineId);
    }

    private static bool IsText(DataQualityRule rule) => rule.Definition is TextQuality || rule.Kind == "text";

    private QualityEngine? FindEngine(DataQualityRule rule) => IsText(rule) ? null
        : _engines.SingleOrDefault(e => e.Info.Types.Contains(rule.Kind, StringComparer.Ordinal));

    private static (QualityPlanResult Result, IExecutableRule? Plan) CompileRule(DataQualityRule rule, DataContract contract, QualityEngine? engine)
    {
        if (engine is null)
        {
            return IsText(rule)
                ? (new(rule, QualityPlanStatus.Unsupported, null, "Text quality rules are not executable.", []), null)
                : (new(rule, QualityPlanStatus.Invalid, null, "No engine is registered for this rule type.", []), null);
        }

        var compiled = engine.Compiler.Compile(rule, new(contract));
        var diagnostics = compiled.Diagnostics;
        if (diagnostics.Count == 0 && compiled.Plans.Count == 1)
            return (new(rule, QualityPlanStatus.Planned, engine.Info.Id, null, []), compiled.Plans[0]);

        var status = QualityPlanStatus.Invalid;
        if (diagnostics.Count > 0 && diagnostics.All(d => d.Kind == CompilationFindingKind.Unsupported))
            status = QualityPlanStatus.Unsupported;
        else if (diagnostics.Any(d => d.Kind == CompilationFindingKind.MissingBinding)
            && diagnostics.All(d => d.Kind != CompilationFindingKind.Invalid))
            status = QualityPlanStatus.NeedsInput;

        var message = status switch
        {
            QualityPlanStatus.Unsupported => "The engine cannot evaluate this rule with its available capabilities.",
            QualityPlanStatus.NeedsInput => "The rule requires additional input or a binding.",
            _ => "The rule configuration or required binding is invalid."
        };
        return (new(rule, status, engine.Info.Id, message, diagnostics), null);
    }

    private static async Task<(RuleResult Execution, bool Failed)> AttemptAsync(IExecutableRule plan, RuleExecutionContext context,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var started = clock.GetUtcNow();
        var timestamp = clock.GetTimestamp();
        try { return (await plan.ExecuteAsync(context, cancellationToken).ConfigureAwait(false), false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Provider exception messages may contain secrets; preserve only execution timing.
            return (new(plan.Descriptor, RuleOutcome.Error, new(null, Complete: false), [], context.ObservationTime,
                started, clock.GetUtcNow(), clock.GetElapsedTime(timestamp)), true);
        }
    }

    private static RuleOutcome NormalizeOutcome(RuleResult execution)
    {
        // Incomplete measurements and timeouts cannot be reported as successful quality evaluations.
        if (execution.Outcome == RuleOutcome.Inconclusive) return RuleOutcome.Error;
        if (!execution.Measurement.Complete && execution.Outcome is RuleOutcome.Passed or RuleOutcome.Failed or RuleOutcome.Warn)
            return RuleOutcome.Error;
        return execution.Outcome;
    }

    private static string? Message(RuleOutcome outcome) => outcome switch
    {
        RuleOutcome.Failed => "The observed output did not satisfy the rule expectation.",
        RuleOutcome.Warn => "The observed output breached a warning threshold.",
        RuleOutcome.Error => "The rule could not be evaluated reliably. Check its configuration, input and runtime.",
        RuleOutcome.Skipped => "The selected rule was intentionally not executed.",
        _ => null
    };
}
