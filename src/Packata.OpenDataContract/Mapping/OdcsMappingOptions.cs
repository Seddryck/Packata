namespace Packata.OpenDataContract.Mapping;

/// <summary>Overrides ODCS selectors by source owner. Unset bindings use the built-in selectors.</summary>
public sealed record OdcsMappingOptions
{
    public static OdcsMappingOptions Default { get; } = new();

    public static OdcsMappingOptions NoCustomPropertyBindings { get; } = new()
    {
        EnableSemanticReferences = false,
        Schema = new()
        {
            AllowAdditionalProperties = OdcsBindingOverride.Disabled,
            EnforcePropertyOrder = OdcsBindingOverride.Disabled,
            CategoryFieldMap = OdcsBindingOverride.Disabled,
        },
        Field = new()
        {
            Categories = OdcsBindingOverride.Disabled,
            DefaultValue = OdcsBindingOverride.Disabled,
            DefaultExpression = OdcsBindingOverride.Disabled,
            PhysicalTypeContext = OdcsBindingOverride.Disabled,
            Unit = OdcsBindingOverride.Disabled,
            UnitReference = OdcsBindingOverride.Disabled,
            QuantityKind = OdcsBindingOverride.Disabled,
        },
        Server = new()
        {
            Delimiter = OdcsBindingOverride.Disabled,
            QuoteChar = OdcsBindingOverride.Disabled,
            LineTerminator = OdcsBindingOverride.Disabled,
            Header = OdcsBindingOverride.Disabled,
            SheetName = OdcsBindingOverride.Disabled,
            SheetNumber = OdcsBindingOverride.Disabled,
            HeaderRows = OdcsBindingOverride.Disabled,
            CommentRows = OdcsBindingOverride.Disabled,
        },
    };

    public bool EnableSemanticReferences { get; init; } = true;

    /// <summary>Exclude API publication destinations when binding local sources.</summary>
    /// <value>True when API servers describe the output interface.</value>
    public bool ExcludeApiServers { get; init; }

    public OdcsSchemaBindings Schema { get; init; } = new();

    public Packata.Measurements.MeasurementVocabulary? MeasurementVocabulary { get; init; }

    /// <summary>Opts into mapping and validating the proposed RFC-0048 spatial profile.</summary>
    /// <value>Whether the proposed spatial profile is enabled.</value>
    /// <value>
    /// Opts into mapping and validating the proposed RFC-0048 spatial profile.
    /// </value>
    public bool EnableSpatialRfc0048 { get; init; }

    /// <summary>Enables the experimental RFC-0069 property unit declaration.</summary>
    /// <value>True when the experimental profile is enabled.</value>
    public bool EnableUcumUnits { get; init; }

    /// <summary>Enables experimental RFC-0071 freshness and latency declarations.</summary>
    /// <value>True when the experimental semantics profile is enabled.</value>
    public bool EnableSlaSemanticsRfc0071 { get; init; }

    /// <summary>Accepts unambiguous legacy SLA duration units when RFC-0069 is enabled.</summary>
    /// <value>True to accept unambiguous aliases when the units profile is enabled.</value>
    public bool AllowLegacySlaUnits { get; init; }

    /// <summary>Enables the experimental RFC-0032 definition resolution capability.</summary>
    /// <value>True to enable declaration checks and allow explicit resolution.</value>
    public bool EnableImportsRfc0032 { get; init; }

    public OdcsFieldBindings Field { get; init; } = new();

    public OdcsServerBindings Server { get; init; } = new();
}

public sealed record OdcsSchemaBindings
{
    public OdcsBindingOverride AllowAdditionalProperties { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride EnforcePropertyOrder { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride CategoryFieldMap { get; init; } = OdcsBindingOverride.BuiltIn;
}

public sealed record OdcsFieldBindings
{
    public OdcsBindingOverride Categories { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride DefaultValue { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride DefaultExpression { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride PhysicalTypeContext { get; init; } = OdcsBindingOverride.BuiltIn;
    public OdcsBindingOverride Unit { get; init; } = OdcsBindingOverride.BuiltIn;
    public OdcsBindingOverride UnitReference { get; init; } = OdcsBindingOverride.BuiltIn;
    public OdcsBindingOverride QuantityKind { get; init; } = OdcsBindingOverride.BuiltIn;
}

public sealed record OdcsServerBindings
{
    public OdcsBindingOverride Delimiter { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride QuoteChar { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride LineTerminator { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride Header { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride SheetName { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride SheetNumber { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride HeaderRows { get; init; } = OdcsBindingOverride.BuiltIn;

    public OdcsBindingOverride CommentRows { get; init; } = OdcsBindingOverride.BuiltIn;
}
