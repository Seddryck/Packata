using Packata.Core.Contracts;
using Native = Packata.OpenDataContract.DataContract;

namespace Packata.OpenDataContract.Mapping;

public static class CanonicalMappingExtensions
{
    /// <summary>Projects explicitly declared measurement metadata into vendor-qualified ODCS properties.</summary>
    public static IReadOnlyList<CustomProperty> ToOdcsMeasurementProperties(this MeasurementDescriptor? measurement, string apiVersion = "v3.2.0")
    {
        if (measurement is null) return [];
        if (Version.TryParse(apiVersion.TrimStart('v'), out var version) && version < new Version(3, 2))
            throw new NotSupportedException("Vendor-qualified measurement properties require ODCS v3.2 or newer. Configure a compatible native mapping for older versions.");
        return new[] { ("unit", measurement.Unit), ("unitReference", measurement.UnitReference), ("quantityKind", measurement.QuantityKind) }
            .Where(item => item.Item2 is not null)
            .Select(item => new CustomProperty { Vendor = "packata", Property = item.Item1, Value = item.Item2 }).ToArray();
    }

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
        if (!ServiceCommitmentMapper.IsDuration(property, commitment.TemporalSemantics is not null)) throw new ArgumentException("An ODCS duration property is required.", nameof(property));
        var declaration = !normalizeUnit && SlaDurationUnits.Matches(commitment.DeclaredDuration, commitment.Duration)
            ? commitment.DeclaredDuration! : SlaDurationUnits.StandardDeclaration(commitment.Duration);
        var semantics = commitment.TemporalSemantics;
        var (element, availabilityElement) = ProjectElements(commitment);
        return new()
        {
            Property = property,
            Value = declaration.Value,
            Unit = declaration.Unit,
            Description = commitment.Description,
            Element = element,
            AvailabilityElement = availabilityElement,
            Scheduler = semantics?.Scheduler,
            Schedule = semantics?.Schedule
        };
    }

    private static (string? Element, string? Availability) ProjectElements(DurationCommitment commitment)
    {
        var semantics = commitment.TemporalSemantics;
        var eventReference = semantics?.EventTime?.Reference;
        var availability = semantics?.AvailabilityTime?.Reference;
        var element = eventReference is not null ? ElementText(eventReference)
            : commitment.Elements.Count == 0 ? null : string.Join(", ", commitment.Elements.Select(ElementText));
        var availabilityElement = availability is null ? null : ElementText(availability);
        if (commitment.DeclaredElements is { } native && commitment.Elements.Count <= 1
            && (eventReference ?? commitment.Elements.SingleOrDefault()) == native.EventReference && availability == native.AvailabilityReference)
        {
            element = native.Element ?? element;
            availabilityElement = native.AvailabilityElement;
        }

        return (element, availabilityElement);
    }

    private static string ElementText(ElementReference item) =>
        item.Field is null ? item.Dataset : $"{item.Dataset}.{item.Field}";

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
