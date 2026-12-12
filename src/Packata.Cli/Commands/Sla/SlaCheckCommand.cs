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
                .WithDescription("Check freshness and latency using declared fields or linked evidence in the ODCS contract. Exit codes: 0 pass, 1 violation, 4 incomplete.")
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

            return await CheckAsync(source, mapped.RequireValue(), mapped.Diagnostics, settings, observationTime, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(exception));
            return CommandOutput.FailureExitCode(exception);
        }
    }

    private static async Task<int> CheckAsync(ContractSource source, DataContract contract, IReadOnlyList<MappingDiagnostic> diagnostics,
        SlaCheckSettings settings, DateTimeOffset observationTime, CancellationToken token)
    {
        var endpoint = settings.Endpoint ?? SlaLinkedEvidence.InferEndpoint(contract) ?? string.Empty;
        IEndpointStreamResolver streams = source.Archive is { } archive
            ? new PreviewService.ArchiveStreamResolver(archive, source.ArchiveDescriptor
                ?? throw new InvalidOperationException("The archive descriptor is unavailable."))
            : new PreviewService.RelativeStreamResolver(source.BaseUri);
        var (bindings, evidenceFindings) = await SlaLinkedEvidence.ReadAsync(source, contract, endpoint, diagnostics, streams, token)
            .ConfigureAwait(false);
        var compiler = new SlaRuleCompiler(bindings);
        var declaration = contract.Sla ?? new();
        var compilation = compiler.Compile(declaration, new(contract, endpoint), SupportedKinds);
        var findings = CollectFindings(compilation, evidenceFindings, diagnostics, bindings.SlaId,
            contract.Endpoints.Count(candidate => candidate.Id == endpoint));

        using var database = CreateDatabase(source.BaseUri, contract, endpoint);
        var readers = PreviewService.CreateFactory(source.BaseUri, database?.RuntimeConnectionsService, streams);
        var limits = new RuleLimits();
        var observations = new SlaEndpointObservations(contract, readers, limits.MaxRows);
        var scheduledTime = settings.ScheduledAt is { } timestamp && SlaEndpointObservations.TryParseInstant(timestamp, out var scheduled)
            ? scheduled.ToUniversalTime() : (DateTimeOffset?)null;
        var report = await RuleRunner.ExecuteAsync([compilation with { Diagnostics = findings }],
            new(observationTime, Limits: limits)
            {
                DecisionPolicy = DecisionPolicies.Find(settings.DecisionPolicy),
                SlaObservations = new(Guid.NewGuid().ToString("N"), observations),
                ScheduledObservationTime = scheduledTime
            }, token)
            .ConfigureAwait(false);
        SlaCheckReport.Write(report, compiler.DeclaredThresholds(declaration), endpoint, observationTime, settings.OutputFormat, Console.Out);
        if (report.Decision is { } decision && report.Results.All(result => result.Outcome != RuleOutcome.Error))
            return decision.Outcome == DecisionOutcome.Reject ? ExitCodes.InvalidDocument : ExitCodes.Success;
        return report switch
        {
            { Passed: true } => ExitCodes.Success,
            { IsComplete: true } => ExitCodes.InvalidDocument,
            _ => IncompleteExitCode
        };
    }

    private static CliDatabase? CreateDatabase(Uri baseUri, DataContract contract, string endpoint)
    {
        if (!contract.Endpoints.Any(candidate => candidate.Id == endpoint && candidate.Location is ConnectionLocation))
            return null;
        return new CliDatabase(new CliConfiguration(), baseUri.IsFile ? baseUri.LocalPath : string.Empty, contract.Endpoints, [], []);
    }

    private static IReadOnlyList<CompilationFinding> CollectFindings(CompilationResult compilation,
        IReadOnlyList<CompilationFinding> evidenceFindings, IReadOnlyList<MappingDiagnostic> diagnostics, string slaId, int endpointCount)
    {
        var unresolvedEvidence = evidenceFindings.Select(finding => finding.ExecutionId).ToHashSet(StringComparer.Ordinal);
        var findings = compilation.Diagnostics.Where(finding => !unresolvedEvidence.Contains(finding.ExecutionId))
            .Concat(evidenceFindings)
            .Concat(diagnostics.Where(item => item.Code is "ODCS004" or "ODCS005")
                .Select(item => new CompilationFinding($"sla:{slaId}:/{item.SourcePath}",
                    item.Code == "ODCS004" ? CompilationFindingKind.Unsupported : CompilationFindingKind.Invalid, item.Code, item.Message)))
            .ToList();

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

        return findings;
    }
}
