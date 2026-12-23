using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal abstract class ContractSourceSettings : DescriptorFormatSettings
{
    [CommandArgument(0, "<SOURCE>")]
    [Description("Contract document to read. Supported locations depend on the command.")]
    public required string Source { get; init; }
}

internal abstract class DescriptorFormatSettings : CommandSettings
{
    [CommandOption("--input-format <FORMAT>")]
    [Description("Input format: auto, odcs, or datapackage. Schema inference also accepts json-schema or linkml.")]
    [DefaultValue("auto")]
    public string InputFormat { get; init; } = "auto";

    protected virtual bool SupportsJsonSchema => false;

    public override ValidationResult Validate() => InputFormat is "auto" or "odcs" or "datapackage"
        || (SupportsJsonSchema && InputFormat is "json-schema" or "linkml")
        ? ValidationResult.Success()
        : ValidationResult.Error("--input-format must be auto, odcs, or datapackage.");
}
