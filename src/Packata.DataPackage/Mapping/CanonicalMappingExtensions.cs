using Packata.Core.Contracts;
using Native = Packata.DataPackage.DataPackage;

namespace Packata.DataPackage.Mapping;

public static class CanonicalMappingExtensions
{
    /// <summary>Applies explicit canonical measurement declarations to a Data Package field.</summary>
    public static void ApplyMeasurement(this Field field, MeasurementDescriptor? measurement)
    {
        ArgumentNullException.ThrowIfNull(field);
        field.Unit = measurement?.Unit;
        field.UnitReference = measurement?.UnitReference;
        field.QuantityKind = measurement?.QuantityKind;
    }

    public static MappingResult<DataContract> ToCanonicalContract(this Native source)
        => source.ToCanonicalContract(DataPackageMappingOptions.Default);

    public static MappingResult<DataContract> ToCanonicalContract(this Native source, DataPackageMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new DataPackageMapper(options).Map(source);
    }
}
