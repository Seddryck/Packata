using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal class ContractSettings : ContractSourceSettings
{
    [CommandOption("--output-format <FORMAT>")]
    [Description("Output representation: text or json.")]
    [DefaultValue("text")]
    public string OutputFormat { get; init; } = "text";

    [CommandOption("-o|--output <PATH>")]
    [Description("Write the result to a new file instead of stdout.")]
    public string? Output { get; init; }

    public override ValidationResult Validate()
    {
        var source = base.Validate();
        if (!source.Successful) return source;
        if (OutputFormat is not ("text" or "json"))
            return ValidationResult.Error("--output-format must be text or json.");
        return OptionValidation.Output(Output);
    }
}

internal sealed class ValidateSettings : ContractSettings
{
    [CommandOption("--schema")]
    [Description("Validate the original descriptor against its selected JSON Schema profile.")]
    public bool Schema { get; init; }

    [CommandOption("--semantic")]
    [Description("Validate declaration semantics without accessing datasets or endpoints.")]
    public bool Semantic { get; init; }

    [CommandOption("--schema-revision <REVISION>")]
    [Description("Select a bundled ODCS schema revision. See 'packata contract schema-revisions'.")]
    public string? SchemaRevision { get; init; }

    public override ValidationResult Validate()
    {
        var validation = base.Validate();
        if (!validation.Successful || SchemaRevision is null) return validation;
        if (Semantic && !Schema) return ValidationResult.Error("--schema-revision requires schema validation. Add --schema or omit --semantic.");
        if (InputFormat == "datapackage") return ValidationResult.Error("--schema-revision is supported only for ODCS descriptors.");
        return validation;
    }
}
