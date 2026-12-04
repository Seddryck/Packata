namespace Packata.Application;

public static class ContractMappingOptionsExtensions
{
    public static ContractMappingOptions WithSpatialTypes(this ContractMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with { Odcs = options.Odcs with { EnableSpatialRfc0048 = true } };
    }

    public static ContractMappingOptions WithUcumUnits(this ContractMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with { Odcs = options.Odcs with { EnableUcumUnits = true } };
    }
}
