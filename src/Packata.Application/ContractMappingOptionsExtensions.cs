namespace Packata.Application;

public static class ContractMappingOptionsExtensions
{
    public static ContractMappingOptions WithSpatialTypes(this ContractMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with { Odcs = options.Odcs with { EnableSpatialRfc0048 = true } };
    }

    public static ContractMappingOptions WithImports(this ContractMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with { Odcs = options.Odcs with { EnableImportsRfc0032 = true } };
    }

    public static ContractMappingOptions WithSlaSemantics(this ContractMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with { Odcs = options.Odcs with { EnableSlaSemanticsRfc0071 = true } };
    }

    public static ContractMappingOptions WithUcumUnits(this ContractMappingOptions options, Action<SlaUnitOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var sla = new SlaUnitOptions();
        configure?.Invoke(sla);
        return options with
        {
            Odcs = options.Odcs with
            {
                EnableUcumUnits = true,
                AllowLegacySlaUnits = options.Odcs.AllowLegacySlaUnits || sla.LegacyUnitsAllowed
            }
        };
    }
}

/// <summary>Configures SLA duration units within the RFC-0069 profile.</summary>
public sealed class SlaUnitOptions
{
    internal bool LegacyUnitsAllowed { get; private set; }

    public SlaUnitOptions AllowLegacyUnits()
    {
        LegacyUnitsAllowed = true;
        return this;
    }
}
