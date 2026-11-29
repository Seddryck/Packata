using System.Globalization;
using Packata.Application;
using Packata.Core.Contracts;
using Packata.Core.Execution;

namespace Packata.Cli;

internal static class SlaCheckReport
{
    public static void Write(RuleEvaluationReport report, IReadOnlyDictionary<string, QualityExpectation> declaredThresholds,
        string endpoint, DateTimeOffset observationTime, string format, TextWriter output, bool linkedEvidence)
    {
        var outcome = report.Passed ? "pass" : report.IsComplete ? "violation" : "incomplete";
        var results = report.Results.Select(result => new
        {
            commitmentId = result.Descriptor.ExecutionId,
            endpoint,
            observationTime,
            policy = PolicyName(result.Descriptor.SlaBinding!.Policy, linkedEvidence),
            target = result.Descriptor.Target,
            sourceId = result.Descriptor.SlaBinding.SourceId,
            window = result.Measurement.SlaWindow,
            outcome = result.Outcome switch { RuleOutcome.Passed => "pass", RuleOutcome.Failed => "violation", _ => "incomplete" },
            measuredValue = result.Measurement.Value?.ToObject(),
            unit = result.Measurement.Unit,
            threshold = Threshold.From(result.Expectations.Single()),
            result.Measurement.Diagnostics
        }).ToArray();
        var findings = report.CompilationFindings.Select(finding => new
        {
            commitmentId = finding.ExecutionId,
            endpoint,
            observationTime,
            outcome = "incomplete",
            threshold = declaredThresholds.TryGetValue(finding.ExecutionId, out var expectation) ? Threshold.From(expectation) : null,
            finding.Code,
            finding.Message
        }).ToArray();

        if (format == "json")
        {
            output.WriteLine(ContractJson.RedactedJson(new { endpoint, observationTime, outcome, results, findings }));
            return;
        }

        output.WriteLine(CommandOutput.Redact($"SLA check for {endpoint} at {observationTime:O}: {outcome}"));
        foreach (var result in results)
        {
            output.WriteLine(CommandOutput.Redact($"{result.outcome}: {result.commitmentId} ({result.policy})"));
            if (result.measuredValue is { } value)
                output.WriteLine($"  Measured: {Display(value)} ({result.unit})");
            output.WriteLine($"  Threshold: {result.threshold.Operator} {Display(result.threshold.Value)}");
            foreach (var diagnostic in result.Diagnostics)
                output.WriteLine($"  {diagnostic.Code}: {diagnostic.Message}");
        }
        foreach (var finding in findings)
        {
            output.WriteLine(CommandOutput.Redact($"{finding.outcome}: {finding.commitmentId} [{finding.Code}] {finding.Message}"));
            if (finding.threshold is { } threshold)
                output.WriteLine($"  Threshold: {threshold.Operator} {Display(threshold.Value)}");
        }
    }

    private static string PolicyName(SlaMeasurementPolicy policy, bool linkedEvidence) => (linkedEvidence, policy) switch
    {
        (true, SlaMeasurementPolicy.AgeOfLatestTimestamp) => "latestTimestampAge",
        (true, SlaMeasurementPolicy.MaximumPairedDeliveryLatency) => "maxTimestampDifference",
        _ => policy.ToString()
    };

    private static string Display(object? value) => value switch
    {
        ContractDuration { CalendarMonths: 0 } duration => duration.Elapsed.ToString("c", CultureInfo.InvariantCulture),
        ContractDuration duration => FormattableString.Invariant($"{duration.CalendarMonths} calendar months + {duration.Elapsed:c}"),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private sealed record Threshold(ExpectationOperator Operator, object? Value)
    {
        public static Threshold From(QualityExpectation expectation) => new(expectation.Operator, expectation.Operand.ToObject());
    }
}
