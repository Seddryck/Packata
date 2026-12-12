using Packata.Core.Contracts;

namespace Packata.Core.Execution;

// Declaration order is aggregation precedence.
public enum DecisionOutcome { Accept,
    Info,
    Warn,
    Reject }

/// <summary>RuleIndex identifies a result by position in the evidence supplied to the policy.</summary>
public sealed record DecisionReason(string Code, int? RuleIndex = null);

public sealed record ExecutionDecision(string? Policy, DecisionOutcome Outcome, IReadOnlyList<DecisionReason> Reasons)
{
    public string? WorkId { get; init; }
}

public sealed record RuleDecisionEvidence(int RuleIndex, RuleOutcome Outcome, string? Severity, bool Complete,
    RuleResult? Evaluation = null, BoundRuleScope? Scope = null);

public sealed record RuleExecutionSummary(IReadOnlyList<RuleDecisionEvidence> Rules,
    IReadOnlyList<CompilationFinding>? CompilationFindings = null);

/// <summary>Evaluates immutable rule evidence independently of rule execution.</summary>
public interface IDecisionPolicy
{
    ExecutionDecision Decide(RuleExecutionSummary results);
}

public sealed class StrictDecisionPolicy : IDecisionPolicy
{
    public ExecutionDecision Decide(RuleExecutionSummary results)
        => DecisionPolicies.Evaluate(results, "strict", DecisionOutcome.Reject, _ => (DecisionOutcome.Reject, "rule-violation"));
}

public sealed class SeverityBasedDecisionPolicy : IDecisionPolicy
{
    public ExecutionDecision Decide(RuleExecutionSummary results)
        => DecisionPolicies.Evaluate(results, "severity-based", DecisionOutcome.Reject, rule => rule.Severity?.ToLowerInvariant() switch
        {
            "warning" => (DecisionOutcome.Warn, "warning-severity-violation"),
            "info" => (DecisionOutcome.Info, "info-severity-violation"),
            "critical" => (DecisionOutcome.Reject, "critical-severity-violation"),
            "error" => (DecisionOutcome.Reject, "error-severity-violation"),
            _ => (DecisionOutcome.Reject, "unclassified-severity-violation")
        });
}

public sealed class AdvisoryDecisionPolicy : IDecisionPolicy
{
    public ExecutionDecision Decide(RuleExecutionSummary results)
        => DecisionPolicies.Evaluate(results, "advisory", DecisionOutcome.Warn, _ => (DecisionOutcome.Warn, "rule-violation"));
}

public sealed class ObservationalDecisionPolicy : IDecisionPolicy
{
    public ExecutionDecision Decide(RuleExecutionSummary results)
        => DecisionPolicies.Evaluate(results, "observational", DecisionOutcome.Info, _ => (DecisionOutcome.Info, "rule-violation"));
}

public static class DecisionPolicies
{
    public static IDecisionPolicy? Find(string? name) => name switch
    {
        "strict" => new StrictDecisionPolicy(),
        "severity-based" => new SeverityBasedDecisionPolicy(),
        "advisory" => new AdvisoryDecisionPolicy(),
        "observational" => new ObservationalDecisionPolicy(),
        _ => null
    };

    internal static ExecutionDecision Evaluate(RuleExecutionSummary summary, string policy, DecisionOutcome insufficient,
        Func<RuleDecisionEvidence, (DecisionOutcome Outcome, string Code)> violation)
    {
        var outcome = DecisionOutcome.Accept;
        var reasons = new List<DecisionReason>();
        foreach (var rule in summary.Rules)
        {
            var (candidate, code) = rule.Outcome switch
            {
                RuleOutcome.Error => (insufficient, "execution-error"),
                RuleOutcome.Inconclusive => (insufficient, "indeterminate-evidence"),
                _ when !rule.Complete => (insufficient, "incomplete-evidence"),
                RuleOutcome.Failed => violation(rule),
                RuleOutcome.Warn => (insufficient is DecisionOutcome.Info ? DecisionOutcome.Info : DecisionOutcome.Warn, "rule-warning"),
                _ => (DecisionOutcome.Accept, "")
            };
            Add(candidate, code, rule.RuleIndex);
        }

        if (summary.CompilationFindings is { Count: > 0 }) Add(insufficient, "compilation-findings");
        if (reasons.Count == 0 && summary.Rules.All(rule => rule.Outcome == RuleOutcome.Skipped))
            Add(insufficient, "no-applicable-evidence");
        return new(policy, outcome, reasons.AsReadOnly());

        void Add(DecisionOutcome candidate, string code, int? index = null)
        {
            if (candidate == DecisionOutcome.Accept) return;
            if (candidate > outcome) outcome = candidate;
            reasons.Add(new(code, index));
        }
    }

    internal static RuleDecisionEvidence Evidence(RuleResult result, int index) =>
        new(index, result.Outcome, result.Descriptor.Metadata?.Severity, result.Measurement.Complete, result, result.Scope);

    internal static RuleDecisionEvidence Evidence(QualityRunResult result, int index)
    {
        if (result.Execution is { } evaluated)
            return new(index, evaluated.Outcome, result.Rule.Metadata.Severity, evaluated.Measurement.Complete, evaluated, result.Scope);
        var notApplicable = result.Outcome == RuleOutcome.Skipped && result.Rule.Definition is TextQuality;
        return new(index, result.Outcome, result.Rule.Metadata.Severity, notApplicable, Scope: result.Scope);
    }

    internal static ExecutionDecision Decide(IDecisionPolicy policy, RuleExecutionSummary summary, string? workId)
    {
        var decision = policy.Decide(summary);
        if (!Enum.IsDefined(decision.Outcome)
            || decision.Reasons.Any(reason => reason.RuleIndex is { } index && !summary.Rules.Any(rule => rule.RuleIndex == index)))
            throw new InvalidOperationException("The decision policy returned an invalid outcome or rule reference.");
        return decision with { Reasons = Array.AsReadOnly(decision.Reasons.ToArray()), WorkId = workId ?? decision.WorkId };
    }
}
