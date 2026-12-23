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
    [CommandOption("--model <PATH>")]
    public string? Model { get; init; }

    [CommandOption("--model-format <FORMAT>")]
    public string? ModelFormat { get; init; }

    [CommandOption("--model-class <NAME>")]
    public string? ModelClass { get; init; }

    [CommandOption("--model-asset <ID>")]
    public string? ModelAsset { get; init; }

    [CommandOption("--model-field <FIELD=SLOT>")]
    public string[] ModelFields { get; init; } = [];

    [CommandOption("--model-slot <NAME>")]
    public string[] ModelSlots { get; init; } = [];

    [CommandOption("--allow-unit-conversion")]
    public bool AllowUnitConversion { get; init; }

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        if (Model is null && HasModelOptions())
            return ValidationResult.Error("Reference model options require --model.");
        if (Model is not null && ModelFormat != "linkml") return ValidationResult.Error("--model requires --model-format linkml.");
        if (ModelClass is null && HasBindingOptions())
            return ValidationResult.Error("Explicit model binding options require --model-class.");
        return result;
    }
    private bool HasBindingOptions() => ModelAsset is not null || ModelFields.Length > 0 || ModelSlots.Length > 0;

    private bool HasModelOptions() => ModelFormat is not null || ModelClass is not null || HasBindingOptions() || AllowUnitConversion;

    [CommandOption("--schema-revision <REVISION>")]
    [Description("Use an exact bundled ODCS schema revision. List revisions with 'packata contract list'.")]
    public string? SchemaRevision { get; init; }

    [CommandOption("--schema")]
    [Description("Validate the original descriptor against its selected JSON Schema profile.")]
    public bool Schema { get; init; }

    [CommandOption("--semantic")]
    [Description("Validate declaration semantics without accessing datasets or endpoints.")]
    public bool Semantic { get; init; }
}
