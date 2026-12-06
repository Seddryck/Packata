using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class SlaCheckSettings : ContractSourceSettings
{
    [CommandOption("--endpoint <ID>")]
    [Description("Exact contract endpoint ID. Defaults to the uniquely applicable endpoint.")]
    public string? Endpoint { get; init; }

    [CommandOption("--as-of <TIMESTAMP>")]
    [Description("ISO 8601 observation time with an explicit UTC offset. Defaults to the current UTC time.")]
    public string? AsOf { get; init; }

    [CommandOption("--scheduled-at <TIMESTAMP>")]
    [Description("Scheduled evaluation time for RFC-0071 freshness commitments that declare a schedule.")]
    public string? ScheduledAt { get; init; }

    [CommandOption("--output-format <FORMAT>")]
    [Description("Report representation: text or json.")]
    [DefaultValue("text")]
    public string OutputFormat { get; init; } = "text";

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        if (Endpoint is not null && string.IsNullOrWhiteSpace(Endpoint))
            return ValidationResult.Error("--endpoint must be non-empty when supplied.");
        if (AsOf is not null && !SlaEndpointObservations.TryParseInstant(AsOf, out _))
            return ValidationResult.Error("--as-of must be an ISO 8601 timestamp with an explicit UTC offset.");
        if (ScheduledAt is not null && !SlaEndpointObservations.TryParseInstant(ScheduledAt, out _))
            return ValidationResult.Error("--scheduled-at must be an ISO 8601 timestamp with an explicit UTC offset.");
        return OutputFormat is "text" or "json" ? ValidationResult.Success()
            : ValidationResult.Error("--output-format must be text or json.");
    }
}
