using Packata.Application;
using Newtonsoft.Json.Linq;
using Packata.Core.Execution;

namespace Packata.Cli;

internal static class DataValidationPresenter
{
    internal static async Task WriteAsync(RuleEvaluationReport report, string format, TextWriter output, CancellationToken token)
    {
        if (format == "json")
        {
            var document = (JObject)ContractJson.RedactedJson(report);
            if (report.Decision is null) document.Remove("decision");
            if (report.WorkId is null) document.Remove("workId");
            foreach (var result in document["results"]!.OfType<JObject>())
            {
                if (result["scope"]?.Type == JTokenType.Null) result.Remove("scope");
            }
            await output.WriteLineAsync(document.ToString().AsMemory(), token).ConfigureAwait(false);
            return;
        }
        foreach (var result in report.Results)
            await WriteResultAsync(result, output, token).ConfigureAwait(false);
        foreach (var finding in report.CompilationFindings)
            await output.WriteLineAsync($"{finding.Kind}: {finding.Code}: {finding.Message}".AsMemory(), token).ConfigureAwait(false);
        await output.WriteLineAsync($"Dataset validation: {Summary(report)}.".AsMemory(), token).ConfigureAwait(false);
        if (report.Decision is { } decision)
            await output.WriteLineAsync($"Decision: {decision.Outcome} ({decision.Policy}).".AsMemory(), token).ConfigureAwait(false);
    }

    private static async Task WriteResultAsync(RuleResult result, TextWriter output, CancellationToken token)
    {
        var identity = CommandOutput.Redact(result.Descriptor.ExecutionId);
        var source = CommandOutput.Redact(result.Descriptor.SourcePath ?? "");
        await output.WriteLineAsync($"{result.Outcome}: {identity} [{source}]".AsMemory(), token).ConfigureAwait(false);
        if (result.Descriptor.Backend == "packata.constraint" && result.Measurement.Value is { } count)
        {
            await output.WriteLineAsync($"  Violating rows: {count.ToObject()} of {result.Measurement.Population} inspected"
                .AsMemory(), token).ConfigureAwait(false);
        }
        foreach (var evidence in result.Measurement.Evidence)
        {
            var value = ContractJson.RedactedJson(evidence.Value.ToObject() ?? "null").ToString(Newtonsoft.Json.Formatting.None);
            await output.WriteLineAsync($"  {evidence.Name}: {value}".AsMemory(), token).ConfigureAwait(false);
        }
        foreach (var diagnostic in result.Measurement.Diagnostics)
            await output.WriteLineAsync($"  {diagnostic.Code}: {diagnostic.Message}".AsMemory(), token).ConfigureAwait(false);
    }

    private static string Summary(RuleEvaluationReport report)
    {
        if (report.Passed) return "passed";
        return report.IsComplete ? "failed" : "incomplete";
    }

    internal static int ExitCode(RuleEvaluationReport report)
    {
        if (report.Results.Any(r => r.Outcome == RuleOutcome.Error)) return 3;
        if (report.Decision is { } decision) return decision.Outcome == DecisionOutcome.Reject ? 1 : 0;
        if (report.Passed) return 0;
        return report.IsComplete ? 1 : 4;
    }
}
