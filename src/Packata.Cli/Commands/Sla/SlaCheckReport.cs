using System.Globalization;
using Newtonsoft.Json.Linq;
using Packata.Application;
using Packata.Core.Contracts;
using Packata.Core.Execution;

namespace Packata.Cli;

internal static class SlaCheckReport
{
    public static void Write(RuleEvaluationReport report, IReadOnlyDictionary<string, QualityExpectation> declaredThresholds,
        string endpoint, DateTimeOffset observationTime, string format, TextWriter output)
    {
        var outcome = report switch
        {
            { Passed: true } => "pass",
            { IsComplete: true } => "violation",
            _ => "incomplete"
        };
        var results = report.Results.Select(result =>
        {
            var binding = result.Descriptor.SlaBinding ?? throw new InvalidOperationException("The SLA result is missing its binding.");
            return new
            {
                commitmentId = result.Descriptor.ExecutionId,
                endpoint,
                observationTime = result.ObservationTime,
                policy = PolicyName(binding.Policy),
                target = result.Descriptor.Target,
                sourceId = binding.SourceId,
                window = result.Measurement.SlaWindow,
                outcome = OutcomeName(result.Outcome),
                measuredValue = result.Measurement.Value?.ToObject(),
                unit = result.Measurement.Unit,
                threshold = Threshold.From(result.Expectations.Single()),
                result.Measurement.Diagnostics
            };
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
            WriteJson(output, new { endpoint, observationTime, outcome, results, findings }, report.Decision);
            return;
        }

        output.WriteLine(CommandOutput.Redact($"SLA check for {endpoint} at {observationTime:O}: {outcome}"));
        WriteDecision(output, report.Decision);
        foreach (var result in results)
        {
            output.WriteLine(CommandOutput.Redact($"{result.outcome}: {result.commitmentId} ({result.policy})"));
            if (result.observationTime != observationTime)
                output.WriteLine($"  Evaluation time: {result.observationTime:O}");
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

    private static void WriteJson(TextWriter output, object report, ExecutionDecision? decision)
    {
        var document = (JObject)ContractJson.RedactedJson(report);
        if (decision is not null) document["decision"] = ContractJson.RedactedJson(decision);
        output.WriteLine(document);
    }

    private static void WriteDecision(TextWriter output, ExecutionDecision? decision)
    {
        if (decision is not null) output.WriteLine($"Decision: {decision.Outcome} ({decision.Policy}).");
    }

    private static string OutcomeName(RuleOutcome outcome) => outcome switch
    {
        RuleOutcome.Passed => "pass",
        RuleOutcome.Failed => "violation",
        _ => "incomplete"
    };

    private static string PolicyName(SlaMeasurementPolicy policy) => policy switch
    {
        SlaMeasurementPolicy.AgeOfLatestTimestamp => "latestTimestampAge",
        SlaMeasurementPolicy.MaximumPairedDeliveryLatency => "maxTimestampDifference",
        _ => policy.ToString()
    };

    private static string Display(object? value) => value switch
    {
        ContractDuration { CalendarMonths: 0 } duration => duration.Elapsed.ToString("c", CultureInfo.InvariantCulture),
        ContractDuration duration => string.Create(CultureInfo.InvariantCulture, $"{duration.CalendarMonths} calendar months + {duration.Elapsed:c}"),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private sealed record Threshold(ExpectationOperator Operator, object? Value)
    {
        public static Threshold From(QualityExpectation expectation) => new(expectation.Operator, expectation.Operand.ToObject());
    }
}
