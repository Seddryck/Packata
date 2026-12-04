using System.ComponentModel;
using Packata.Application;
using Packata.Application.Resolution;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class ResolveSettings : ContractSourceSettings
{
    [CommandOption("-o|--output <PATH>")]
    [Description("Write the materialized contract to a new file. Defaults to stdout.")]
    public string? Output { get; init; }

    [CommandOption("--strict")]
    [Description("Fail when a targeted definition cannot be resolved.")]
    public bool Strict { get; init; }

    [CommandOption("--without-provenance")]
    [Description("Remove semanticDefinition links after successful resolution.")]
    public bool WithoutProvenance { get; init; }

    [CommandOption("--schema-revision <REVISION>")]
    [Description("Validate the result against a bundled ODCS schema revision.")]
    public string? SchemaRevision { get; init; }

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        return InputFormat == "datapackage" ? ValidationResult.Error("Definition resolution requires an ODCS contract.")
            : OptionValidation.Output(Output);
    }
}

internal sealed class ResolveCommand : AsyncCommand<ResolveSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ResolveSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var options = new DefinitionResolutionOptions(settings.Output, settings.Strict, settings.WithoutProvenance, settings.SchemaRevision);
            var result = await DefinitionResolutionService.ResolveAsync(settings.Source, new CliConfiguration().MappingOptions().WithImports(),
                options, cancellationToken).ConfigureAwait(false);
            foreach (var diagnostic in result.Diagnostics) CommandOutput.Diagnostic(diagnostic);
            if (result.Validation is { } validation)
            {
                foreach (var diagnostic in validation.Diagnostics)
                    CommandOutput.Diagnostic(new(diagnostic.Code, diagnostic.Severity, diagnostic.SourcePath, diagnostic.Message));
            }
            if (result.Content is null) return ExitCodes.InvalidDocument;

            cancellationToken.ThrowIfCancellationRequested();
            using var output = new OutputDestination(settings.Output);
            output.Writer.Write(result.Content);
            output.Commit();
            return ExitCodes.Success;
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(exception));
            return CommandOutput.FailureExitCode(exception);
        }
    }
}
