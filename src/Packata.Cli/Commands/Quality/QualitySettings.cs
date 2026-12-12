using System.ComponentModel;
using Packata.Core.Execution;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal abstract class QualityFilterSettings : ContractSourceSettings
{
    [CommandOption("--id <ID>")]
    [Description("Select an exact rule ID; repeatable (OR).")]
    public string[] Id { get; init; } = [];
    [CommandOption("--asset <NAME>")]
    [Description("Select an exact asset name; repeatable (OR).")]
    public string[] Asset { get; init; } = [];
    [CommandOption("--field <NAME>")]
    [Description("Select an exact field path; requires --asset; repeatable (OR).")]
    public string[] Field { get; init; } = [];
    [CommandOption("--type <TYPE>")]
    [Description("Select an ODCS rule type; repeatable (OR).")]
    public string[] Type { get; init; } = [];
    [CommandOption("--dimension <DIMENSION>")]
    [Description("Select a quality dimension; repeatable (OR).")]
    public string[] Dimension { get; init; } = [];
    [CommandOption("--tag <TAG>")]
    [Description("Select an exact rule tag; repeatable (OR).")]
    public string[] Tag { get; init; } = [];

    internal QualityFilters Filters => new() { Id = Id, Asset = Asset, Field = Field, Type = Type, Dimension = Dimension, Tag = Tag };

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        try { Filters.Validate(); }
        catch (ArgumentException e) { return ValidationResult.Error(e.Message); }
        return ValidationResult.Success();
    }
}

internal sealed class QualitySettings : QualityFilterSettings
{
    [CommandOption("--connector <SCHEME=ID>")]
    [Description("Override a connector preference for this invocation; repeatable.")]
    public string[] Connectors { get; init; } = [];
    [CommandOption("--connection-env <ENDPOINT=VARIABLE>")]
    [Description("Read a runtime endpoint connection URL from an environment variable; repeatable.")]
    public string[] ConnectionEnvironment { get; init; } = [];
    [CommandOption("--output-format <FORMAT>")]
    [Description("OORS serialization: json or yaml (default: json).")]
    public string OutputFormat { get; init; } = "json";
    [CommandOption("-o|--output <PATH>")]
    [Description("Write the OORS report to a new file instead of stdout.")]
    public string? Output { get; init; }
    [CommandOption("--sql-read-only-credentials")]
    [Description("Assert that database credentials enforce read-only SQL access. SQLite is enforced automatically.")]
    public bool SqlReadOnlyCredentials { get; init; }
    [CommandOption("--scope <NAME>")]
    [Description("Select a named scope declared on each selected rule.")]
    public string? Scope { get; init; }
    [CommandOption("--scope-param <NAME=VALUE>")]
    [Description("Bind a scope parameter; repeatable.")]
    public string[] ScopeParameters { get; init; } = [];

    internal const string DecisionPolicyError = "--decision-policy must be strict, severity-based, advisory, or observational.";

    [CommandOption("--decision-policy <NAME>")]
    [Description("Override the selected rules' decision policies for this run.")]
    public string? DecisionPolicy { get; init; }

    internal ScopeSelection? ScopeSelection()
    {
        if (Scope is null && ScopeParameters.Length == 0) return null;
        if (string.IsNullOrWhiteSpace(Scope)) throw new ScopeSelectionException("--scope-param requires a non-empty --scope name.");
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in ScopeParameters)
        {
            var separator = parameter.IndexOf('=');
            if (separator <= 0 || string.IsNullOrWhiteSpace(parameter[..separator])
                || !parameters.TryAdd(parameter[..separator], parameter[(separator + 1)..]))
                throw new ScopeSelectionException("Supply each --scope-param once using name=value.");
        }
        return new(Scope, parameters);
    }

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        if (OutputFormat is not ("json" or "yaml")) return ValidationResult.Error("--output-format must be json or yaml (OORS).");
        if (DecisionPolicy is not null && DecisionPolicies.Find(DecisionPolicy) is null)
            return ValidationResult.Error(DecisionPolicyError);
        try { ScopeSelection(); }
        catch (ScopeSelectionException error) { return ValidationResult.Error(error.Message); }
        return OptionValidation.Output(Output);
    }
}

internal sealed class QualityPlanSettings : QualityFilterSettings
{
    [CommandOption("--output-format <FORMAT>")]
    [Description("Plan output format: text or json (default: text).")]
    public string OutputFormat { get; init; } = "text";

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        return OutputFormat is "text" or "json" ? ValidationResult.Success() : ValidationResult.Error("--output-format must be text or json.");
    }
}
