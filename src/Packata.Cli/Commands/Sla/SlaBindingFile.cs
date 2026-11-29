using System.Globalization;
using Packata.Core.Contracts;
using Packata.Core.Execution;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Packata.Cli;

internal sealed class SlaBindingFile
{
    public const string EndpointSource = "endpoint";

    public string? SlaId { get; init; }
    public Binding?[]? Bindings { get; init; }

    public static async Task<SlaEvaluationBindings> ReadAsync(string path, string endpoint, CancellationToken token)
    {
        var text = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
        try
        {
            var file = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithDuplicateKeyChecking().Build().Deserialize<SlaBindingFile>(text);
            if (file is null || string.IsNullOrWhiteSpace(file.SlaId) || file.Bindings is null)
                throw new FormatException();
            var bindings = file.Bindings
                .Where(binding => string.IsNullOrWhiteSpace(binding?.EndpointId) || binding.EndpointId == endpoint)
                .Select(binding => (binding ?? throw new FormatException()).ToModel());
            return new(file.SlaId, bindings);
        }
        catch (Exception exception) when (exception is YamlException or ArgumentException or FormatException
            or OverflowException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new ContractOperationException("SLA_BINDINGS_INVALID", "$.bindings",
                "Invalid SLA bindings file. Check the YAML, commitment references, lookback and time zone IDs.");
        }
    }

    internal sealed class Binding
    {
        public Commitment? Commitment { get; init; }
        public Target? Target { get; init; }
        public string? EndpointId { get; init; }
        public string? SourceId { get; init; }
        public SlaMeasurementPolicy Policy { get; init; }
        public string? TimestampField { get; init; }
        public string? EndTimestampField { get; init; }
        public string? Lookback { get; init; }
        public string? SourceTimeZone { get; init; }
        public string? CalendarTimeZone { get; init; }

        public SlaEvaluationBinding ToModel()
        {
            if (Commitment is not { Kind: { } kind, Index: >= 0 } || !Enum.IsDefined(kind) || !Enum.IsDefined(Policy))
                throw new FormatException();

            return new(new(kind, Commitment.Index), new(Target?.AssetId ?? string.Empty, Target?.FieldPath),
                EndpointId ?? string.Empty, SourceId ?? string.Empty, Policy, TimestampField ?? string.Empty,
                Lookback is null ? null : new ContractDuration(0, TimeSpan.ParseExact(Lookback, "c", CultureInfo.InvariantCulture)),
                EndTimestampField: EndTimestampField, SourceTimeZone: FindZone(SourceTimeZone), CalendarTimeZone: FindZone(CalendarTimeZone));
        }

        private static TimeZoneInfo? FindZone(string? id) => id is null ? null : TimeZoneInfo.FindSystemTimeZoneById(id);
    }

    internal sealed class Commitment
    {
        public SlaCommitmentKind? Kind { get; init; }
        public int Index { get; init; } = -1;
    }

    internal sealed class Target
    {
        public string? AssetId { get; init; }
        public string[]? FieldPath { get; init; }
    }
}
