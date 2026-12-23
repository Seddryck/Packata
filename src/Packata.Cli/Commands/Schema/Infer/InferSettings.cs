using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class InferSettings : StagingCommandSettings
{
    [CommandArgument(0, "[SOURCE]")]
    [Description("Existing descriptor or JSON Schema document.")]
    public string? Source { get; init; }

    [CommandOption("--file <PATH_OR_URL>")]
    [Description("Infer directly from a local file or HTTP(S) URL.")]
    public string? File { get; init; }

    [CommandOption("--file-format <FORMAT>")]
    [Description("Override the direct file format: csv, tsv, psv, xls, xlsx, parquet, or pqt.")]
    public string? FileFormat { get; init; }

    [CommandOption("--table <NAME>")]
    [Description("Infer directly from a database table or view. Requires a connection environment variable.")]
    public string? Table { get; init; }

    [CommandOption("--catalog <NAME>")]
    [Description("Catalog qualifier for a direct database object.")]
    public string? Catalog { get; init; }

    [CommandOption("--schema <NAME>")]
    [Description("Schema qualifier for a direct database object.")]
    public string? Schema { get; init; }

    internal bool IsDirect => File is not null || Table is not null;

    [CommandOption("--asset <ID>")]
    [Description("Descriptor asset ID, or an ID for a newly inferred asset (default: dataset).")]
    public string? Asset { get; init; }

    [CommandOption("--output-format <FORMAT>")]
    [Description("New descriptor format for direct or JSON Schema inference: odcs (YAML) or datapackage (JSON).")]
    public string? OutputFormat { get; init; }

    [CommandOption("--class <NAME>")]
    public string? ClassName { get; init; }

    [CommandOption("--allow-loss")]
    [Description("Allow LinkML projection and target-representation losses with diagnostics.")]
    public bool AllowLoss { get; init; }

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
    [Description("Excel worksheet name. Select the worksheet by name or number.")]
    public string? SheetName { get; init; }

    [CommandOption("--sheet-number <NUMBER>")]
    [Description("Excel worksheet number, starting at one.")]
    public int? SheetNumber { get; init; }

    public override ValidationResult Validate()
    {
        var source = base.Validate();
        if (!source.Successful) return source;
        if ((ClassName is not null || AllowLoss) && InputFormat != "linkml") return ValidationResult.Error("--class requires --input-format linkml.");
        var mode = ValidateInputSelection();
        if (!mode.Successful) return mode;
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
        if (IsDirect || InputFormat is "json-schema" or "linkml")
        {
            if (Write) return ValidationResult.Error("--write requires an existing descriptor.");
            if (Asset is not null && string.IsNullOrWhiteSpace(Asset)) return ValidationResult.Error("--asset must be nonempty.");
            if (Output is not null && OutputFormat is not ("odcs" or "datapackage"))
                return ValidationResult.Error("New descriptor output requires --output-format odcs or datapackage.");
            if (Output is null && OutputFormat is not null)
                return ValidationResult.Error("--output-format requires --output.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(Asset)) return ValidationResult.Error("--asset is required.");
            if (OutputFormat is not null) return ValidationResult.Error("--output-format requires direct input or --input-format json-schema.");
        }
        return OptionValidation.Output(Output);
    }

    private ValidationResult ValidateInputSelection()
    {
        var count = new[] { Source, File, Table }.Count(input => input is not null);
        if (count != 1)
            return ValidationResult.Error("Choose exactly one input: SOURCE, --file, or --table with --connection-env VARIABLE.");
        if (IsDirect && InputFormat != "auto")
            return ValidationResult.Error("--input-format applies only to descriptor or JSON Schema input.");
        return File is { } file ? ValidateDirectFile(file) : ValidateWithoutFile();
    }

    private ValidationResult ValidateWithoutFile()
    {
        if (FileFormat is not null)
            return ValidationResult.Error("--file-format requires --file and a supported file format.");
        return Table is { } table ? ValidateDirectTable(table) : ValidateNoTableQualifiers();
    }

    private ValidationResult ValidateDirectFile(string file)
    {
        if (FileFormat is { } format && !IsSupportedFileFormat(format))
            return ValidationResult.Error("--file-format requires --file and a supported file format.");
        if (string.IsNullOrWhiteSpace(file) || ConnectionEnvironment.Length > 0
            || AccessTokenFileEnvironment.Length > 0 || Connectors.Length > 0)
            return ValidationResult.Error("--file requires a nonempty path or URL and cannot be combined with database options.");
        return ValidateNoTableQualifiers();
    }

    private ValidationResult ValidateNoTableQualifiers() => Catalog is null && Schema is null
        ? ValidationResult.Success()
        : ValidationResult.Error("--catalog and --schema require --table.");

    private ValidationResult ValidateDirectTable(string table)
    {
        if (ConnectionEnvironment.Length != 1 || !IsEnvironmentVariableName(ConnectionEnvironment[0]))
            return ValidationResult.Error("--table requires one --connection-env VARIABLE containing the name of an environment variable.");
        if (string.IsNullOrWhiteSpace(table) || IsBlankQualifier(Catalog) || IsBlankQualifier(Schema))
            return ValidationResult.Error("Supply a nonempty database object and nonempty qualifiers.");
        if (table.Contains('.') && (Catalog is not null || Schema is not null))
            return ValidationResult.Error("Use an unqualified --table with --catalog or --schema.");
        return ValidationResult.Success();
    }

    private static bool IsSupportedFileFormat(string format) =>
        format is "csv" or "tsv" or "psv" or "xls" or "xlsx" or "parquet" or "pqt";

    private static bool IsBlankQualifier(string? value) => value is not null && string.IsNullOrWhiteSpace(value);

    private static bool IsEnvironmentVariableName(string name) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] == '_')
        && name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
}
