namespace Packata.Core.Contracts;

/// <summary>Explicit, independently optional measurement declarations.</summary>
public sealed record MeasurementDescriptor(string? Unit = null, string? UnitReference = null, string? QuantityKind = null);

/// <summary>Reusable decimal affine conversion plan, independent of the UCUM implementation.</summary>
public readonly record struct UnitConversionPlan(decimal Scale, decimal Offset)
{
    public decimal Convert(decimal value) => checked((value * Scale) + Offset);
    public double Convert(double value) => (value * (double)Scale) + (double)Offset;
}
