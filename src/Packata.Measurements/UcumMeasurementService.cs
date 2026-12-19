using System.Xml.Linq;
using Fhir.Metrics;
using Packata.Core.Contracts;

namespace Packata.Measurements;

/// <summary>Case-sensitive UCUM interpretation using the pinned Fhir.Metrics definitions.</summary>
public static class UcumMeasurementService
{
    private static readonly Lazy<SystemOfUnits> System = new(UCUM.Load);
    private static readonly Lazy<HashSet<string>> SpecialUnits = new(ReadSpecialUnits);

    public static UnitConversionPlan Bind(MeasurementDescriptor source, MeasurementDescriptor target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        var difference = MeasurementVocabulary.Identifier("quantitykind", "TemperatureDifference");
        var sourceDifference = source.QuantityKind == difference;
        var targetDifference = target.QuantityKind == difference;
        var sourceUnit = source.Unit ?? throw new ArgumentException("Source UCUM unit is missing.");
        var targetUnit = target.Unit ?? throw new ArgumentException("Target UCUM unit is missing.");
        var plan = Bind(sourceUnit, targetUnit);
        if (sourceDifference != targetDifference)
            throw new ArgumentException("Temperature differences require explicit TemperatureDifference quantity kinds on both properties.");
        if (sourceDifference)
        {
            if (Temperature(sourceUnit) is null || Temperature(targetUnit) is null)
                throw new ArgumentException("Temperature differences currently support K, Cel and [degF].");
            return plan with { Offset = 0 };
        }
        return plan;
    }
    public static UnitConversionPlan Bind(string source, string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (source == target)
        {
            Validate(source);
            return new(1, 0);
        }
        lock (System.Value)
        {
            var from = Temperature(source);
            var to = Temperature(target);
            if (from is not null && to is not null)
                return new(from.Value.Scale / to.Value.Scale, (from.Value.Offset - to.Value.Offset) / to.Value.Scale);

            var sourceCanonical = Canonical(source);
            var targetCanonical = Canonical(target);
            if (!Quantity.SameDimension(sourceCanonical, targetCanonical)
                && !(IsDimensionless(sourceCanonical) && IsDimensionless(targetCanonical)))
                throw new IncompatibleUnitException(source, target);
            var scale = (sourceCanonical.Value / targetCanonical.Value).ToDecimal();
            if (scale == 0) throw new ArgumentException($"UCUM conversion from '{source}' to '{target}' has no representable decimal scale.");
            return new(scale, 0);
        }
    }

    public static void Validate(string unit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(unit);
        lock (System.Value)
        {
            if (Temperature(unit) is not null) return;
            _ = Parse(unit);
        }
    }

    private static bool IsDimensionless(Quantity quantity) => quantity.Metric.Axes.All(axis => axis.Unit.Symbol == "1");

    private static Metric Parse(string unit)
    {
        if (unit.Any(char.IsWhiteSpace) || unit.Contains('(') || unit.Contains(')'))
            throw new ArgumentException($"Unsupported UCUM grammar in '{unit}'.");
        try { return System.Value.Metric(unit); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new ArgumentException($"Invalid or unsupported UCUM unit '{unit}'.", exception);
        }
    }

    private static Quantity Canonical(string unit)
    {
        var metric = Parse(unit);
        if (metric.Axes.Any(axis => SpecialUnits.Value.Contains(axis.Unit.Symbol)))
            throw new ArgumentException($"Unsupported special or nonlinear UCUM conversion for '{unit}'.");
        Quantity canonical;
        try { canonical = System.Value.Canonical(new Quantity(Exponential.One, metric)); }
        catch (InvalidCastException exception) { throw new ArgumentException($"Unsupported UCUM conversion for '{unit}'.", exception); }
        if (!canonical.IsInBaseUnits())
            throw new ArgumentException($"Unsupported UCUM conversion for '{unit}'.");
        return canonical;
    }

    private static UnitConversionPlan? Temperature(string unit) => unit switch
    {
        "K" => new(1, 0),
        "Cel" => new(1, 273.15m),
        "[degF]" => new(5m / 9m, 273.15m - (32m * (5m / 9m))),
        _ => null,
    };

    private static HashSet<string> ReadSpecialUnits()
    {
        using var stream = typeof(UCUM).Assembly.GetManifestResourceStream("Fhir.Metrics.Data.ucum-essence.xml")
            ?? throw new InvalidOperationException("The pinned UCUM definitions are missing.");
        return XDocument.Load(stream).Descendants().Where(element => element.Name.LocalName == "unit"
            && (string?)element.Attribute("isSpecial") == "yes")
            .Select(element => (string?)element.Attribute("Code")).OfType<string>().ToHashSet(StringComparer.Ordinal);
    }
}

public sealed class IncompatibleUnitException(string source, string target)
    : ArgumentException($"UCUM units '{source}' and '{target}' have incompatible dimensions.");