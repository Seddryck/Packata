namespace Packata.DataPackage.Mapping;

/// <summary>Configures the bindings in field-level packata:customProperties lists.</summary>
public sealed record DataPackageMappingOptions
{
    public static DataPackageMappingOptions Default { get; } = new();

    public static DataPackageMappingOptions NoCustomPropertyBindings { get; } = new()
    {
        EnableSemanticReferences = false,
        DefaultValue = DataPackageBindingOverride.Disabled,
        DefaultExpression = DataPackageBindingOverride.Disabled,
        PhysicalTypeContext = DataPackageBindingOverride.Disabled,
        Unit = DataPackageBindingOverride.Disabled,
        UnitReference = DataPackageBindingOverride.Disabled,
        QuantityKind = DataPackageBindingOverride.Disabled,
    };

    public bool EnableSemanticReferences { get; init; } = true;

    public DataPackageBindingOverride DefaultValue { get; init; } = DataPackageBindingOverride.BuiltIn;

    public DataPackageBindingOverride DefaultExpression { get; init; } = DataPackageBindingOverride.BuiltIn;

    public DataPackageBindingOverride PhysicalTypeContext { get; init; } = DataPackageBindingOverride.BuiltIn;
    public Packata.Measurements.MeasurementVocabulary? MeasurementVocabulary { get; init; }

    public DataPackageBindingOverride Unit { get; init; } = DataPackageBindingOverride.BuiltIn;
    public DataPackageBindingOverride UnitReference { get; init; } = DataPackageBindingOverride.BuiltIn;
    public DataPackageBindingOverride QuantityKind { get; init; } = DataPackageBindingOverride.BuiltIn;
}
