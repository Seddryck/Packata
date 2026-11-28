using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class SlaCheckSettings : ContractSourceSettings
{
    [CommandOption("--endpoint <ID>", isRequired: true)]
    [Description("Exact endpoint ID declared by the contract.")]
    public string Endpoint { get; init; } = string.Empty;

    [CommandOption("--bindings <PATH>", isRequired: true)]
    [Description("YAML file with slaId and bindings entries that name the commitment, target, endpointId, sourceId and policy.")]
    public string Bindings { get; init; } = string.Empty;

    [CommandOption("--as-of <TIMESTAMP>")]
    [Description("ISO 8601 observation time with an explicit UTC offset. Defaults to the current UTC time.")]
    public string? AsOf { get; init; }

    [CommandOption("--output-format <FORMAT>")]
    [Description("Report representation: text or json.")]
    [DefaultValue("text")]
    public string OutputFormat { get; init; } = "text";

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        if (string.IsNullOrWhiteSpace(Endpoint) || string.IsNullOrWhiteSpace(Bindings))
            return ValidationResult.Error("--endpoint and --bindings must be non-empty.");
        if (AsOf is not null && !SlaEndpointObservations.TryParseInstant(AsOf, out _))
            return ValidationResult.Error("--as-of must be an ISO 8601 timestamp with an explicit UTC offset.");
        return OutputFormat is "text" or "json" ? ValidationResult.Success()
            : ValidationResult.Error("--output-format must be text or json.");
    }
}
