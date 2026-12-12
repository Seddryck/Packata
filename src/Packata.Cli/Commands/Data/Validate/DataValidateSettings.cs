using Packata.Application;
using Packata.Core.Execution;
using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class DataValidateSettings : ContractSourceSettings
{
    [CommandOption("--structure")]
    [Description("Check column presence, order, and schema metadata. With neither flag, run both kinds of checks.")]
    public bool Structure { get; init; }

    [CommandOption("--constraint")]
    [Description("Check declared schema constraints against values. With neither flag, run both kinds of checks.")]
    public bool Constraint { get; init; }

    public DatasetValidationChecks Checks => (Structure, Constraint) switch
    {
        (true, false) => DatasetValidationChecks.Structure,
        (false, true) => DatasetValidationChecks.Constraint,
        _ => DatasetValidationChecks.Both
    };

    [CommandOption("--asset <ID>")]
    [Description("Asset to validate; default is all declared assets.")]
    public string? Asset { get; init; }

    [CommandOption("--output-format <FORMAT>")]
    [Description("Output representation: text or json.")]
    [DefaultValue("text")]
    public string OutputFormat { get; init; } = "text";

    [CommandOption("--decision-policy <NAME>")]
    [Description("Apply an execution decision policy to the completed checks.")]
    public string? DecisionPolicy { get; init; }

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        if (DecisionPolicy is not null && DecisionPolicies.Find(DecisionPolicy) is null)
            return ValidationResult.Error(QualitySettings.DecisionPolicyError);
        if (Asset is not null && string.IsNullOrWhiteSpace(Asset)) return ValidationResult.Error("--asset must be non-empty.");
        return OutputFormat is "text" or "json" ? ValidationResult.Success()
            : ValidationResult.Error("--output-format must be text or json.");
    }
}
