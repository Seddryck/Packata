using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Execution;

namespace Packata.Core.Testing.Execution;

public sealed class DecisionPolicyTests
{
    [TestCase(RuleOutcome.Passed, "critical", true, DecisionOutcome.Accept, DecisionOutcome.Accept, DecisionOutcome.Accept, DecisionOutcome.Accept)]
    [TestCase(RuleOutcome.Failed, "critical", true, DecisionOutcome.Reject, DecisionOutcome.Reject, DecisionOutcome.Warn, DecisionOutcome.Info)]
    [TestCase(RuleOutcome.Failed, "error", true, DecisionOutcome.Reject, DecisionOutcome.Reject, DecisionOutcome.Warn, DecisionOutcome.Info)]
    [TestCase(RuleOutcome.Failed, "WaRnInG", true, DecisionOutcome.Reject, DecisionOutcome.Warn, DecisionOutcome.Warn, DecisionOutcome.Info)]
    [TestCase(RuleOutcome.Failed, "INFO", true, DecisionOutcome.Reject, DecisionOutcome.Info, DecisionOutcome.Warn, DecisionOutcome.Info)]
    [TestCase(RuleOutcome.Failed, null, true, DecisionOutcome.Reject, DecisionOutcome.Reject, DecisionOutcome.Warn, DecisionOutcome.Info)]
    [TestCase(RuleOutcome.Failed, "unrecognized", true, DecisionOutcome.Reject, DecisionOutcome.Reject, DecisionOutcome.Warn, DecisionOutcome.Info)]
    [TestCase(RuleOutcome.Inconclusive, "warning", false, DecisionOutcome.Reject, DecisionOutcome.Reject, DecisionOutcome.Warn, DecisionOutcome.Info)]
    [TestCase(RuleOutcome.Passed, "info", false, DecisionOutcome.Reject, DecisionOutcome.Reject, DecisionOutcome.Warn, DecisionOutcome.Info)]
    [TestCase(RuleOutcome.Error, "info", false, DecisionOutcome.Reject, DecisionOutcome.Reject, DecisionOutcome.Warn, DecisionOutcome.Info)]
    public void BuiltInPolicyMatrix(RuleOutcome rule, string? severity, bool complete,
        DecisionOutcome strict, DecisionOutcome severityBased, DecisionOutcome advisory, DecisionOutcome observational)
    {
        IDecisionPolicy[] policies = [new StrictDecisionPolicy(), new SeverityBasedDecisionPolicy(),
            new AdvisoryDecisionPolicy(), new ObservationalDecisionPolicy()];
        var decisions = policies.Select(policy => policy.Decide(new([new(0, rule, severity, complete)]))).ToArray();
        Assert.That(decisions.Select(decision => decision.Outcome), Is.EqualTo(new[] { strict, severityBased, advisory, observational }));
        if (strict != DecisionOutcome.Accept)
            Assert.That(decisions.Select(decision => decision.Reasons.Single().RuleIndex), Is.All.EqualTo(0));
    }

    [Test]
    public void PoliciesDistinguishSkippedEmptyAndFailedEvidence()
    {
        var policy = new StrictDecisionPolicy();
        var passed = new RuleDecisionEvidence(0, RuleOutcome.Passed, null, true);
        var skipped = new RuleDecisionEvidence(1, RuleOutcome.Skipped, null, true);
        Assert.That(policy.Decide(new([passed, skipped])).Outcome, Is.EqualTo(DecisionOutcome.Accept));
        Assert.That(policy.Decide(new([skipped])).Reasons.Single().Code, Is.EqualTo("no-applicable-evidence"));
        Assert.That(policy.Decide(new([])).Outcome, Is.EqualTo(DecisionOutcome.Reject));
        Assert.That(policy.Decide(new([new(0, RuleOutcome.Error, null, false)])).Reasons.Single().Code, Is.EqualTo("execution-error"));
        Assert.That(policy.Decide(new([new(0, RuleOutcome.Failed, null, true)])).Reasons.Single().Code, Is.EqualTo("rule-violation"));
    }

    [Test]
    public async Task SharedRunnerAcceptsCustomPolicyAndAllowsReprocessingWithoutRerunning()
    {
        var context = new RuleExecutionContext(DateTimeOffset.UnixEpoch) { WorkId = "batch-001" };
        var rule = new MeasuredExecutableRule(new("check", null, null, RuleCategory.Quality, new("orders"), "test", "1"),
            new(QualityInputScope.Observation), new Measurement(), new ExpectationAssertionPlan([new(ExpectationOperator.Equal, QualityValue.From(2))]));
        var report = await RuleRunner.ExecuteAsync([new([rule], [])], context.WithDecisionPolicy(new CustomPolicy()));
        var strict = report.WithDecisionPolicy(new StrictDecisionPolicy());
        Assert.Multiple(() =>
        {
            Assert.That(report.Decision?.Outcome, Is.EqualTo(DecisionOutcome.Info));
            Assert.That(report.Decision?.WorkId, Is.EqualTo("batch-001"));
            Assert.That(strict.Decision?.Outcome, Is.EqualTo(DecisionOutcome.Reject));
            Assert.That(strict.Results, Is.SameAs(report.Results));
            Assert.That(report.Results.Single().Outcome, Is.EqualTo(RuleOutcome.Failed));
        });
    }

    private sealed class CustomPolicy : IDecisionPolicy
    {
        public ExecutionDecision Decide(RuleExecutionSummary results)
            => new("custom", DecisionOutcome.Info, [new("review-measurement", results.Rules.Single().RuleIndex)]);
    }

    private sealed class Measurement : IMeasurementPlan
    {
        public ValueTask<RuleMeasurement> MeasureAsync(RuleExecutionContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(new RuleMeasurement(QualityValue.From(1)));
    }
}
