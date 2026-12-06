using System.Collections;
using System.Globalization;
using Packata.Core.Contracts;
using Packata.Core.Execution;
using Packata.Core.Reading;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Packata.Cli;

internal static class SlaLinkedEvidence
{
    public static string? InferEndpoint(DataContract contract)
    {
        if (contract.Endpoints.Count == 1) return contract.Endpoints[0].Id;
        var commitments = (contract.Sla?.Freshness ?? []).Concat(contract.Sla?.Latency ?? []).ToArray();
        if (commitments.Length == 0) return null;
        var candidates = contract.Endpoints.Where(endpoint =>
            commitments.All(commitment => ResolveTarget(contract, commitment.Elements, endpoint.Id) is not null))
            .Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0].Id : null;
    }

    public static async Task<(SlaEvaluationBindings Bindings, CompilationFinding[] Findings)> ReadAsync(
        ContractSource source, DataContract contract, string endpoint, IReadOnlyList<MappingDiagnostic> diagnostics,
        IEndpointStreamResolver streams, CancellationToken token)
    {
        var bindings = new List<SlaEvaluationBinding>();
        var findings = new List<CompilationFinding>();
        var slaId = contract.Identity.Id;
        var identities = new SlaRuleCompiler(new(slaId, []));
        if (source.NativeDocument is not Packata.OpenDataContract.DataContract native)
        {
            findings.Add(new($"sla:{slaId}", CompilationFindingKind.Unsupported, "SLA_EVIDENCE_REQUIRES_ODCS",
                "Linked SLA evidence requires an ODCS contract."));
            return (new(slaId, bindings), findings.ToArray());
        }

        var files = new Dictionary<string, EvidenceFile?>(StringComparer.Ordinal);
        var slaSemantics = source.MappingOptions.Odcs.EnableSlaSemanticsRfc0071;
        foreach (var (commitment, declaration) in SupportedCommitments(native, diagnostics, slaSemantics, token))
        {
            var executionId = identities.GetExecutionId(commitment);
            var (link, finding) = ReadLink(declaration.CustomProperties, executionId);
            var (binding, problem) = finding is null
                ? await BindLinkedEvidenceAsync(link, files, streams, contract, commitment, endpoint, executionId, token).ConfigureAwait(false)
                : BindWithoutLink(finding, slaSemantics, contract, commitment, endpoint, executionId);
            if (binding is not null) bindings.Add(binding);
            if (problem is not null) findings.Add(problem);
        }
        return (new(slaId, bindings), findings.ToArray());
    }

    private static (SlaEvaluationBinding? Binding, CompilationFinding? Finding) BindWithoutLink(
        CompilationFinding finding, bool slaSemantics, DataContract contract, SlaCommitmentReference commitment,
        string endpoint, string executionId)
        => slaSemantics && finding.Code == "MISSING_SLA_EVIDENCE" ? DeriveBinding(contract, commitment, endpoint, executionId) : (null, finding);

    private static async Task<(SlaEvaluationBinding? Binding, CompilationFinding? Finding)> BindLinkedEvidenceAsync(
        (string File, string Entry) link, Dictionary<string, EvidenceFile?> files, IEndpointStreamResolver streams,
        DataContract contract, SlaCommitmentReference commitment, string endpoint, string executionId, CancellationToken token)
    {
        var measurement = await ReadEntryAsync(link, files, streams, token).ConfigureAwait(false);
        if (measurement is null)
        {
            return (null, new(executionId, CompilationFindingKind.Invalid, "SLA_EVIDENCE_UNAVAILABLE",
                "The evidence file could not be read or does not contain the requested entry."));
        }

        var target = ResolveCommitmentTarget(contract, commitment, endpoint);
        if (target is null)
        {
            return (null, new(executionId, CompilationFindingKind.Invalid, "SLA_EVIDENCE_TARGET_UNRESOLVED",
                "The commitment must resolve to one contract asset on the selected endpoint."));
        }

        var binding = measurement.Bind(commitment, target, endpoint);
        return binding is null
            ? (null, new(executionId, CompilationFindingKind.Invalid, "INVALID_SLA_EVIDENCE_ENTRY",
                "The evidence entry must declare one applicable policy and its required fields."))
            : (binding, null);
    }

    private static async Task<Entry?> ReadEntryAsync((string File, string Entry) link, Dictionary<string, EvidenceFile?> files,
        IEndpointStreamResolver streams, CancellationToken token)
    {
        if (!files.TryGetValue(link.File, out var evidence))
        {
            evidence = await LoadAsync(link.File, streams, token).ConfigureAwait(false);
            files.Add(link.File, evidence);
        }

        return evidence?.Evidence?.GetValueOrDefault(link.Entry);
    }

    private static IEnumerable<(SlaCommitmentReference Reference, Packata.OpenDataContract.ServiceLevelAgreementProperty Declaration)> SupportedCommitments(
        Packata.OpenDataContract.DataContract native, IReadOnlyList<MappingDiagnostic> diagnostics, bool slaSemantics, CancellationToken token)
    {
        var rejected = diagnostics.Where(item => item.Code is "ODCS004" or "ODCS005")
            .Select(item => item.SourcePath).ToHashSet(StringComparer.Ordinal);
        var freshness = 0;
        var latency = 0;
        for (var index = 0; index < native.SlaProperties.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (rejected.Contains($"slaProperties/{index.ToString(CultureInfo.InvariantCulture)}")) continue;
            var declaration = native.SlaProperties[index];
            var reference = declaration.Property.ToLowerInvariant() switch
            {
                "freshness" => new SlaCommitmentReference(SlaCommitmentKind.Freshness, freshness++),
                "fr" when slaSemantics => new SlaCommitmentReference(SlaCommitmentKind.Freshness, freshness++),
                "latency" or "ly" => new SlaCommitmentReference(SlaCommitmentKind.Latency, latency++),
                _ => (SlaCommitmentReference?)null
            };
            if (reference is { } commitment)
                yield return (commitment, declaration);
        }
    }

    private static ((string File, string Entry) Link, CompilationFinding? Finding) ReadLink(
        IEnumerable<Packata.OpenDataContract.CustomProperty> properties, string executionId)
    {
        var links = properties.Where(item => item.Vendor == "packata" && item.Property == "evidence").Take(2).ToArray();
        if (links.Length == 0)
        {
            return (default, new(executionId, CompilationFindingKind.MissingBinding, "MISSING_SLA_EVIDENCE",
                "The commitment needs a Packata evidence reference."));
        }
        if (links.Length != 1 || links[0].Value is not IDictionary { Count: 2 } link
            || link["file"] is not string file || !IsRelativeFile(file)
            || link["entry"] is not string entry || string.IsNullOrWhiteSpace(entry))
        {
            return (default, new(executionId, CompilationFindingKind.Invalid, "INVALID_SLA_EVIDENCE_REFERENCE",
                "Declare exactly one evidence reference with a relative file and an entry name."));
        }
        return ((file, entry), null);
    }

    private static (SlaEvaluationBinding? Binding, CompilationFinding? Finding) DeriveBinding(
        DataContract contract, SlaCommitmentReference commitment, string endpoint, string executionId)
    {
        var semantics = ResolveCommitment(contract, commitment)?.TemporalSemantics;
        var freshness = commitment.Kind == SlaCommitmentKind.Freshness;
        if (!freshness && semantics?.AvailabilityTime is null)
        {
            return (null, new(executionId, CompilationFindingKind.MissingBinding, "SLA_DELIVERY_EVIDENCE_MISSING",
                "Latency needs explicit evidence or a declared availability timestamp."));
        }

        var target = ResolveCommitmentTarget(contract, commitment, endpoint);
        if (target is null || semantics?.EventTime is not { } eventTime)
        {
            return (null, new(executionId, CompilationFindingKind.MissingBinding, "SLA_EVIDENCE_TARGET_UNRESOLVED",
                "The declared timestamps must resolve to one asset on the selected endpoint."));
        }

        var policy = freshness ? SlaMeasurementPolicy.AgeOfLatestTimestamp : SlaMeasurementPolicy.MaximumPairedDeliveryLatency;
        return (new(commitment, target, endpoint, SlaEndpointObservations.SourceId, policy, eventTime.Column,
            EndTimestampField: semantics.AvailabilityTime?.Column) { ScanEntireSource = true }, null);
    }

    private static QualityTarget? ResolveCommitmentTarget(DataContract contract, SlaCommitmentReference commitment, string endpoint)
        => ResolveCommitment(contract, commitment) is { } declaration ? ResolveTarget(contract, declaration.Elements, endpoint) : null;

    private static DurationCommitment? ResolveCommitment(DataContract contract, SlaCommitmentReference commitment)
    {
        var declarations = commitment.Kind == SlaCommitmentKind.Freshness ? contract.Sla?.Freshness : contract.Sla?.Latency;
        return declarations is not null && commitment.Index < declarations.Count ? declarations[commitment.Index] : null;
    }

    private static QualityTarget? ResolveTarget(DataContract contract, IReadOnlyList<ElementReference> elements, string endpoint)
    {
        if (elements.Count > 1) return null;
        var element = elements.SingleOrDefault();
        var assets = contract.Assets.Where(asset => (element is null || asset.Id == element.Dataset || asset.Name == element.Dataset)
            && (asset.EndpointBindings.Count == 0 || asset.EndpointBindings.Any(binding => binding.EndpointId == endpoint)))
            .Take(2).ToArray();
        return assets.Length == 1 ? new(assets[0].Id, element?.Field?.Split('.')) : null;
    }

    private static bool IsRelativeFile(string file) => !string.IsNullOrWhiteSpace(file)
        && file[0] != '/' && file.IndexOfAny(['\\', ':', '%', '?', '#']) < 0
        && Uri.TryCreate(file, UriKind.Relative, out _);

    private static async Task<EvidenceFile?> LoadAsync(string file, IEndpointStreamResolver streams, CancellationToken token)
    {
        try
        {
            await using var stream = await streams.OpenAsync(file, token).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var yaml = await reader.ReadToEndAsync(token).ConfigureAwait(false);
            return new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithDuplicateKeyChecking().Build().Deserialize<EvidenceFile>(yaml);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException
            or YamlException or ContractOperationException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    internal sealed class EvidenceFile
    {
        public Dictionary<string, Entry?>? Evidence { get; init; }
    }

    internal sealed class Entry
    {
        public Source? Source { get; init; }
        public FreshnessPolicy? LatestTimestampAge { get; init; }
        public LatencyPolicy? MaxTimestampDifference { get; init; }

        public SlaEvaluationBinding? Bind(SlaCommitmentReference reference, QualityTarget target, string endpoint)
        {
            if (reference.Kind == SlaCommitmentKind.Freshness && LatestTimestampAge is { } freshness
                && MaxTimestampDifference is null && Source is null && !string.IsNullOrWhiteSpace(freshness.TimestampField))
            {
                return new(reference, target, endpoint, SlaEndpointObservations.SourceId,
                    SlaMeasurementPolicy.AgeOfLatestTimestamp, freshness.TimestampField) { ScanEntireSource = true };
            }

            if (reference.Kind == SlaCommitmentKind.Latency && MaxTimestampDifference is { } latency
                && LatestTimestampAge is null && Source?.Window is { } window
                && !string.IsNullOrWhiteSpace(latency.StartTimestampField) && !string.IsNullOrWhiteSpace(latency.EndTimestampField)
                && window.TimestampField == latency.EndTimestampField
                && TimeSpan.TryParseExact(window.Lookback, "c", CultureInfo.InvariantCulture, out var lookback) && lookback > TimeSpan.Zero)
            {
                return new(reference, target, endpoint, SlaEndpointObservations.SourceId, SlaMeasurementPolicy.MaximumPairedDeliveryLatency,
                    latency.StartTimestampField, new(0, lookback), latency.EndTimestampField);
            }

            return null;
        }
    }

    internal sealed class Source
    {
        public Window? Window { get; init; }
    }

    internal sealed class Window
    {
        public string? TimestampField { get; init; }
        public string? Lookback { get; init; }
    }

    internal sealed class FreshnessPolicy
    {
        public string? TimestampField { get; init; }
    }

    internal sealed class LatencyPolicy
    {
        public string? StartTimestampField { get; init; }
        public string? EndTimestampField { get; init; }
    }
}
