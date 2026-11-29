using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class InferSettings : StagingCommandSettings
{
    [CommandOption("--asset <ID>")]
    [Description("Descriptor asset name, or an ID for JSON Schema inference (default: dataset).")]
    public string? Asset { get; init; }

    [CommandOption("--output-format <FORMAT>")]
    [Description("Descriptor format for JSON Schema inference: odcs (YAML) or datapackage (JSON).")]
    public string? OutputFormat { get; init; }

    protected override bool SupportsJsonSchema => true;

    [CommandOption("-o|--output <PATH>")]
    [Description("Write an enriched copy or a new descriptor without modifying the source.")]
    public string? Output { get; init; }

    [CommandOption("--write")]
    [Description("Atomically update an ordinary local descriptor; remote/archive sources are rejected.")]
    public bool Write { get; init; }

    [CommandOption("--maximum-records <COUNT>")]
    [Description("Maximum number of CSV/Excel records to sample; ignored for databases.")]
    [DefaultValue(1000)]
    public int MaximumRecords { get; init; } = 1000;

    [CommandOption("--maximum-bytes <COUNT>")]
    [Description("CSV sample byte limit or Excel workbook byte limit; ignored for databases.")]
    public long? MaximumBytes { get; init; }

    [CommandOption("--culture <NAME>")]
    [Description("Culture used for inferred CSV values; ignored for databases.")]
    [DefaultValue("")]
    public string Culture { get; init; } = string.Empty;

    [CommandOption("--header <MODE>")]
    [Description("CSV/Excel header mode: auto, present, or absent; ignored for databases.")]
    [DefaultValue("auto")]
    public string Header { get; init; } = "auto";

    [CommandOption("--no-dialect-inference")]
    [Description("Use contract dialect hints without inferring the CSV dialect.")]
    public bool NoDialectInference { get; init; }

    [CommandOption("--sheet-name <NAME>")]
    [Description("Excel worksheet name; mutually exclusive with --sheet-number.")]
    public string? SheetName { get; init; }

    [CommandOption("--sheet-number <NUMBER>")]
    [Description("Excel worksheet number, starting at one.")]
    public int? SheetNumber { get; init; }

    public override ValidationResult Validate()
    {
        var source = base.Validate();
        if (!source.Successful) return source;
        if (Write && Output is not null)
            return ValidationResult.Error("--output and --write cannot be combined.");
        if (SheetName is not null && SheetNumber is not null)
            return ValidationResult.Error("--sheet-name and --sheet-number cannot be combined.");
        if (SheetNumber <= 0 || (SheetName is not null && string.IsNullOrWhiteSpace(SheetName)))
            return ValidationResult.Error("Excel worksheet selection must be a nonempty name or a positive number.");
        if (MaximumRecords <= 0)
            return ValidationResult.Error("--maximum-records must be positive.");
        if (MaximumBytes <= 0)
            return ValidationResult.Error("--maximum-bytes must be positive when specified.");
        if (Header.ToLowerInvariant() is not ("auto" or "present" or "absent"))
            return ValidationResult.Error("--header must be auto, present, or absent.");
        try
        {
            if (!string.IsNullOrWhiteSpace(Culture))
                _ = System.Globalization.CultureInfo.GetCultureInfo(Culture);
        }
        catch (System.Globalization.CultureNotFoundException)
        {
            return ValidationResult.Error($"Unknown culture '{Culture}'.");
        }
        if (InputFormat == "json-schema")
        {
            if (Write) return ValidationResult.Error("--write requires an existing descriptor and cannot be used with JSON Schema.");
            if (Asset is not null && string.IsNullOrWhiteSpace(Asset)) return ValidationResult.Error("--asset must be nonempty.");
            if (Output is not null && OutputFormat is not ("odcs" or "datapackage"))
                return ValidationResult.Error("JSON Schema output requires --output-format odcs or datapackage.");
            if (Output is null && OutputFormat is not null)
                return ValidationResult.Error("--output-format requires --output.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(Asset)) return ValidationResult.Error("--asset is required.");
            if (OutputFormat is not null) return ValidationResult.Error("--output-format requires --input-format json-schema.");
        }
        return OptionValidation.Output(Output);
    }
}
