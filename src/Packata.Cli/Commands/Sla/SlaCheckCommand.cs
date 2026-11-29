using Packata.Core.Contracts;
using Packata.Core.Execution;
using Packata.Core.Reading;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class SlaCheckCommand : AsyncCommand<SlaCheckSettings>
{
    private const int IncompleteExitCode = 4;
    private static readonly HashSet<SlaCommitmentKind> SupportedKinds = [SlaCommitmentKind.Freshness, SlaCommitmentKind.Latency];

    public static void Configure(IConfigurator configuration)
    {
        configuration.AddBranch("sla", sla =>
        {
            sla.SetDescription("Check service commitments against a deployment.");
            sla.AddCommand<SlaCheckCommand>("check")
                .WithDescription("Check declared freshness and latency using linked evidence. Exit codes: 0 pass, 1 violation, 4 incomplete.")
                .WithExample("sla", "check", "orders.odcs.yaml", "--endpoint", "production",
                    "--as-of", "2026-11-28T10:00:00Z", "--output-format", "json");
        });
    }

    public override async Task<int> ExecuteAsync(CommandContext context, SlaCheckSettings settings, CancellationToken cancellationToken)
    {
        var observationTime = settings.AsOf is { } text && SlaEndpointObservations.TryParseInstant(text, out var asOf)
            ? asOf.ToUniversalTime() : DateTimeOffset.UtcNow;
        try
        {
            using var source = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken, retainArchive: true).ConfigureAwait(false);
            var mapped = ContractSelection.Map(source, cancellationToken);
            foreach (var diagnostic in mapped.Diagnostics) CommandOutput.Diagnostic(diagnostic);
            if (!mapped.IsSuccessful) return ExitCodes.InvalidDocument;

            var contract = mapped.RequireValue();
            var endpoint = settings.Endpoint ?? SlaLinkedEvidence.InferEndpoint(contract) ?? string.Empty;
            IEndpointStreamResolver streams = source.Archive is { } archive
                ? new PreviewService.ArchiveStreamResolver(archive, source.ArchiveDescriptor!)
                : new PreviewService.RelativeStreamResolver(source.BaseUri);
            var (bindings, evidenceFindings) = settings.Bindings is { } bindingsFile
                ? (await SlaBindingFile.ReadAsync(bindingsFile, endpoint, cancellationToken).ConfigureAwait(false), Array.Empty<CompilationFinding>())
                : await SlaLinkedEvidence.ReadAsync(source, contract, endpoint, mapped.Diagnostics, streams, cancellationToken).ConfigureAwait(false);
            var compiler = new SlaRuleCompiler(bindings);
            var declaration = contract.Sla ?? new();
            var compilation = compiler.Compile(declaration, new(contract, endpoint), SupportedKinds);
            var unresolvedEvidence = evidenceFindings.Select(finding => finding.ExecutionId).ToHashSet(StringComparer.Ordinal);
            compilation = compilation with
            {
                Diagnostics = compilation.Diagnostics.Where(finding => !unresolvedEvidence.Contains(finding.ExecutionId)).Concat(evidenceFindings).ToArray()
            };
            var readers = PreviewService.CreateFactory(source.BaseUri, streams: streams);
            var report = await EvaluateAsync(contract, readers, compilation, bindings.SlaId, mapped.Diagnostics,
                endpoint, observationTime, cancellationToken)
                .ConfigureAwait(false);
            SlaCheckReport.Write(report, compiler.DeclaredThresholds(declaration), endpoint, observationTime,
                settings.OutputFormat, Console.Out, linkedEvidence: settings.Bindings is null);
            return report.Passed ? ExitCodes.Success : report.IsComplete ? ExitCodes.InvalidDocument : IncompleteExitCode;
        }
        catch (ContractOperationException exception) when (exception.Diagnostic.Code == "SLA_BINDINGS_INVALID")
        {
            CommandOutput.Diagnostic(exception.Diagnostic);
            return ExitCodes.Invocation;
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(exception));
            return CommandOutput.FailureExitCode(exception);
        }
    }

    private static async ValueTask<RuleEvaluationReport> EvaluateAsync(DataContract contract, IDataEndpointReaderFactory readers,
        CompilationResult compilation, string slaId, IReadOnlyList<MappingDiagnostic> diagnostics, string endpoint,
        DateTimeOffset observationTime, CancellationToken token)
    {
        var findings = compilation.Diagnostics.Concat(diagnostics.Where(item => item.Code is "ODCS004" or "ODCS005")
            .Select(item => new CompilationFinding($"sla:{slaId}:/{item.SourcePath}",
                item.Code == "ODCS004" ? CompilationFindingKind.Unsupported : CompilationFindingKind.Invalid, item.Code, item.Message)))
            .ToList();

        var endpointCount = contract.Endpoints.Count(candidate => candidate.Id == endpoint);
        if (endpointCount != 1)
        {
            findings.Add(new($"sla:{slaId}", CompilationFindingKind.Invalid, "SLA_ENDPOINT_UNRESOLVED",
                "The selected endpoint must identify exactly one deployment in the contract."));
        }
        if (findings.Count == 0 && compilation.Plans.Count == 0)
        {
            findings.Add(new($"sla:{slaId}", CompilationFindingKind.MissingBinding, "SLA_COMMITMENTS_MISSING",
                "The contract declares no SLA commitments to check."));
        }

        var limits = new RuleLimits();
        var observations = new SlaEndpointObservations(contract, readers, limits.MaxRows);
        return await RuleRunner.ExecuteAsync([compilation with { Diagnostics = findings }],
            new(observationTime, Limits: limits) { SlaObservations = new(Guid.NewGuid().ToString("N"), observations) }, token)
            .ConfigureAwait(false);
    }
}
