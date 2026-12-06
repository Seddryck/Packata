using Packata.Core.Contracts;
using Native = Packata.OpenDataContract.DataContract;

namespace Packata.OpenDataContract.Mapping;

public static class CanonicalMappingExtensions
{
    /// <summary>Projects the canonical asset's measures for inclusion among an ODCS schema object's properties.</summary>
    public static MappingResult<IReadOnlyList<SchemaProperty>> ToOdcsMeasureProperties(this DataAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        var diagnostics = new List<MappingDiagnostic>();
        var measures = asset.Schema?.Measures ?? [];
        var properties = measures.Select((measure, index) =>
            MeasureMapper.ToProperty(measure, $"schema/{asset.Name}/measures/{index}", diagnostics)).ToArray();
        return new(properties, diagnostics);
    }

    /// <summary>Projects a duration commitment into an ODCS duration property.</summary>
    /// <remarks>Retains the mapped declaration when it still describes the duration. Otherwise uses RFC-0070 codes for elapsed durations.</remarks>
    public static ServiceLevelAgreementProperty ToOdcsDurationProperty(this DurationCommitment commitment, string property,
        bool normalizeUnit = false)
    {
        ArgumentNullException.ThrowIfNull(commitment);
        if (!ServiceCommitmentMapper.IsDuration(property)) throw new ArgumentException("An ODCS duration property is required.", nameof(property));
        var declaration = !normalizeUnit && SlaDurationUnits.Matches(commitment.DeclaredDuration, commitment.Duration)
            ? commitment.DeclaredDuration! : SlaDurationUnits.StandardDeclaration(commitment.Duration);
        return new()
        {
            Property = property,
            Value = declaration.Value,
            Unit = declaration.Unit,
            Description = commitment.Description,
            Element = commitment.Elements.Count == 0 ? null : string.Join(", ", commitment.Elements.Select(item =>
                item.Field is null ? item.Dataset : $"{item.Dataset}.{item.Field}"))
        };
    }

    public static MappingResult<Packata.Core.Contracts.DataContract> ToCanonicalContract(this Native source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new OpenDataContractMapper().Map(source);
    }

    public static MappingResult<Packata.Core.Contracts.DataContract> ToCanonicalContract(this Native source, OdcsMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new OpenDataContractMapper(options).Map(source);
    }
}
