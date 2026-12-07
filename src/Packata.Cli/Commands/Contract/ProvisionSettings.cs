using System.ComponentModel;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class ProvisionSettings : DatabaseCommandSettings
{
    [CommandOption("--target <URL>")]
    [Description("Target database connection URL. Prefer --target-env for credentials.")]
    public string? Target { get; init; }

    [CommandOption("--target-env <VARIABLE>")]
    [Description("Read the target connection URL from an environment variable during execution.")]
    public string? TargetEnvironment { get; init; }

    [CommandOption("--dialect <ID>")]
    [Description("Offline SQL dialect. Required for schema planning with --target-env or an unrecognized URL scheme.")]
    public string? Dialect { get; init; }

    [CommandOption("--schema-only")]
    [Description("Deploy schema without loading data.")]
    public bool SchemaOnly { get; init; }

    [CommandOption("--data-only")]
    [Description("Append bound data to existing tables without deploying schema.")]
    public bool DataOnly { get; init; }

    [CommandOption("--dry-run")]
    [Description("Show the planned SQL and data operations without accessing databases.")]
    public bool DryRun { get; init; }

    [CommandOption("--replace")]
    [Description("Drop existing target tables before creating them. Requires confirmation or --yes.")]
    public bool Replace { get; init; }

    [CommandOption("--yes")]
    [Description("Explicitly approve replacement without an interactive prompt.")]
    public bool Yes { get; init; }

    internal string? OptionError()
    {
        if ((Target is null) == (TargetEnvironment is null) ||
            (Target is not null && string.IsNullOrWhiteSpace(Target)) ||
            (TargetEnvironment is not null && string.IsNullOrWhiteSpace(TargetEnvironment)))
            return "Specify exactly one database target using --target or --target-env.";
        if (SchemaOnly && DataOnly)
            return "--schema-only and --data-only are mutually exclusive.";
        if (Replace && DataOnly)
            return "--replace requires schema deployment.";
        if (!DataOnly && TargetEnvironment is not null && string.IsNullOrWhiteSpace(Dialect))
            return "--target-env requires --dialect when planning schema operations.";
        return null;
    }
}
