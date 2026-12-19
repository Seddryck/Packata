namespace Packata.Core.Contracts;

/// <summary>Declared derivation of an output field within an asset.</summary>
/// <param name="TargetPath">Field path using physical names when available.</param>
/// <param name="Sources">Declared source datasets and any resolved field dependencies.</param>
/// <param name="Logic">Original transformation expression.</param>
/// <param name="Description">Business description of the transformation.</param>
/// <param name="IsIdentity">Whether the output copies the input field unchanged.</param>
public sealed record FieldLineage(
    IReadOnlyList<string> TargetPath,
    IReadOnlyList<LineageSource> Sources,
    string? Logic = null,
    string? Description = null,
    bool IsIdentity = false)
{
    public UnitConversionTransformation? UnitConversion { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsComputed => UnitConversion is not null || IsComputedLogic(Logic);

    public static bool IsUnitConversionLogic(string? logic) => logic?.Trim() is { } text
        && (text.StartsWith("ucum::", StringComparison.Ordinal) || text.StartsWith("unit::", StringComparison.Ordinal)
            || text.StartsWith("unit-conversion", StringComparison.Ordinal));

    public static bool IsComputedLogic(string? logic) => IsUnitConversionLogic(logic) || GetExpressifExpression(logic) is not null;

    /// <summary>Returns the row expression when the transformation explicitly opts in to Expressif.</summary>
    public static string? GetExpressifExpression(string? logic)
    {
        const string prefix = "expressif::";
        var trimmed = logic?.Trim();
        return trimmed?.StartsWith(prefix, StringComparison.Ordinal) == true
            ? trimmed[prefix.Length..].Trim() : null;
    }
}

/// <summary>A declared input dataset with optional resolved column dependencies.</summary>
/// <param name="Reference">Original source reference from the contract.</param>
/// <param name="AssetId">Canonical asset ID when the source is declared in the same contract.</param>
/// <param name="Fields">Resolved input field names, using physical names when available.</param>
public sealed record LineageSource(string Reference, string? AssetId, IReadOnlyList<string> Fields);

/// <summary>Explicit native conversion of a referenced numeric field to the target measurement unit.</summary>
public sealed record UnitConversionTransformation(UnitConversionPlan? Plan = null);
