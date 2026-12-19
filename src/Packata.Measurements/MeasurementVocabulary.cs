using Packata.Core.Contracts;

namespace Packata.Measurements;

/// <summary>Offline QUDT identities and UCUM cross-references from a versioned snapshot.</summary>
public sealed class MeasurementVocabulary
{
    private readonly Dictionary<string, string[]> units;
    private readonly Dictionary<string, string[]> kinds;
    public string Version { get; }
    public static MeasurementVocabulary Default { get; } = LoadBuiltIn();

    public MeasurementVocabulary(string version, TextReader unitRecords, TextReader quantityKindRecords)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(unitRecords);
        ArgumentNullException.ThrowIfNull(quantityKindRecords);
        Version = version;
        units = Read(unitRecords, 4);
        kinds = Read(quantityKindRecords, 2);
    }

    private static MeasurementVocabulary LoadBuiltIn()
    {
        var assembly = typeof(MeasurementVocabulary).Assembly;
        using var units = new StreamReader(assembly.GetManifestResourceStream("Packata.Measurements.Vocabulary.qudt-3.5.5-units.tsv")
            ?? throw new InvalidOperationException("The pinned QUDT unit snapshot is missing."));
        using var kinds = new StreamReader(assembly.GetManifestResourceStream("Packata.Measurements.Vocabulary.qudt-3.5.5-quantitykinds.tsv")
            ?? throw new InvalidOperationException("The pinned QUDT quantity-kind snapshot is missing."));
        return new("3.5.5", units, kinds);
    }

    private static Dictionary<string, string[]> Read(TextReader reader, int columnCount)
    {
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            var columns = line.Split('\t');
            if (columns.Length != columnCount || string.IsNullOrWhiteSpace(columns[0])) throw new FormatException("Invalid QUDT snapshot record.");
            result.Add(columns[0], columns[1..].Select(value => value == "-" ? "" : value).ToArray());
        }
        return result;
    }

    internal string[]? FindUnit(string uri) => Find(uri, "unit", units);
    internal string[]? FindKind(string uri) => Find(uri, "quantitykind", kinds);

    // QUDT uses HTTP identifiers as vocabulary keys; these URIs are never requested.
    internal static string Identifier(string category, string identifier)
        => new UriBuilder(Uri.UriSchemeHttp, "qudt.org") { Path = $"vocab/{category}/{identifier}" }.Uri.AbsoluteUri;

    private static string[]? Find(string uri, string category, Dictionary<string, string[]> entries)
    {
        var prefix = Identifier(category, "");
        return uri.StartsWith(prefix, StringComparison.Ordinal) ? entries.GetValueOrDefault(uri[prefix.Length..]) : null;
    }
}

public static class MeasurementValidation
{
    public static MeasurementDescriptor? Read(string? logicalType, object? unit, object? reference, object? kind,
        string path, ICollection<MappingDiagnostic> diagnostics, MeasurementVocabulary? vocabulary = null)
    {
        if (unit is null && reference is null && kind is null) return null;
        vocabulary ??= MeasurementVocabulary.Default;
        var descriptor = new MeasurementDescriptor(ReadText(unit, "unit", path, diagnostics),
            ReadText(reference, "unitReference", path, diagnostics), ReadText(kind, "quantityKind", path, diagnostics));
        ValidateMeasurement(logicalType, descriptor, vocabulary, path, diagnostics);
        return descriptor;
    }

    private static void ValidateMeasurement(string? logicalType, MeasurementDescriptor descriptor, MeasurementVocabulary vocabulary,
        string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (!IsNumeric(logicalType))
            diagnostics.Add(new("MEASUREMENT_TYPE", MappingSeverity.Error, path, "Measurement declarations require a numeric field."));
        ValidateUcum(descriptor.Unit, path, diagnostics);
        var knownUnit = Resolve(descriptor.UnitReference, vocabulary.FindUnit, vocabulary.Version, path, diagnostics);
        var knownKind = Resolve(descriptor.QuantityKind, vocabulary.FindKind, vocabulary.Version, path, diagnostics);
        if (knownUnit is not null)
        {
            CheckEquivalence(descriptor, knownUnit, vocabulary.Version, path, diagnostics);
            if (knownKind is not null && descriptor.QuantityKind is { } quantityKind)
                CheckQuantityKind(quantityKind, knownUnit, knownKind, vocabulary.Version, path, diagnostics);
        }
    }

    private static bool IsNumeric(string? logicalType) => logicalType is "number" or "integer" or "float" or "decimal";

    private static string? ReadText(object? value, string name, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (value is null) return null;
        if (value is string text && !string.IsNullOrWhiteSpace(text)) return text;
        diagnostics.Add(new("MEASUREMENT_VALUE", MappingSeverity.Error, path, $"Measurement {name} must be a non-empty string."));
        return null;
    }

    private static void ValidateUcum(string? code, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (code is null) return;
        try { UcumMeasurementService.Validate(code); }
        catch (ArgumentException error) { diagnostics.Add(new("MEASUREMENT_UCUM", MappingSeverity.Error, path, error.Message)); }
    }

    private static string[]? Resolve(string? value, Func<string, string[]?> lookup, string version,
        string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (value is null) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out _))
            diagnostics.Add(new("MEASUREMENT_URI", MappingSeverity.Error, path, $"'{value}' must be an absolute URI."));
        else if (lookup(value) is { } found) return found;
        else diagnostics.Add(new("MEASUREMENT_UNRESOLVED", MappingSeverity.Warning, path, $"'{value}' could not be resolved in QUDT {version}."));
        return null;
    }

    private static void CheckEquivalence(MeasurementDescriptor descriptor, string[] knownUnit, string version,
        string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (descriptor.Unit is not { } declared) return;
        var codes = knownUnit[0].Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (codes is not [var mapped])
        {
            diagnostics.Add(new("MEASUREMENT_UNVERIFIED", MappingSeverity.Warning, path, $"No unique UCUM cross-reference for '{descriptor.UnitReference}' in QUDT {version}."));
            return;
        }
        try
        {
            var conversion = UcumMeasurementService.Bind(descriptor, descriptor with { Unit = mapped });
            if (conversion != new UnitConversionPlan(1, 0))
                diagnostics.Add(new("MEASUREMENT_EQUIVALENCE", MappingSeverity.Error, path, $"UCUM '{declared}' is not equivalent to QUDT unit '{descriptor.UnitReference}'."));
        }
        catch (IncompatibleUnitException error)
        {
            diagnostics.Add(new("MEASUREMENT_EQUIVALENCE", MappingSeverity.Error, path, error.Message));
        }
        catch (ArgumentException)
        {
            diagnostics.Add(new("MEASUREMENT_UNVERIFIED", MappingSeverity.Warning, path, $"UCUM equivalence with '{descriptor.UnitReference}' is unverified in QUDT {version}."));
        }
    }

    private static void CheckQuantityKind(string quantityKind, string[] knownUnit, string[] knownKind, string version,
        string path, ICollection<MappingDiagnostic> diagnostics)
    {
        var kinds = knownUnit[1].Split('|', StringSplitOptions.RemoveEmptyEntries);
        var kindId = quantityKind.Split('/')[^1];
        if (knownUnit[2].Length > 0 && knownKind[0].Length > 0 && knownUnit[2] != knownKind[0])
            diagnostics.Add(new("MEASUREMENT_QUANTITY_KIND", MappingSeverity.Error, path, $"QUDT {version} declares incompatible dimensions for the unit and quantity kind."));
        else if (!kinds.Contains(kindId, StringComparer.Ordinal))
            diagnostics.Add(new("MEASUREMENT_QUANTITY_KIND", MappingSeverity.Warning, path, $"The unit and quantity kind relationship is unverified in QUDT {version}."));
    }
}
