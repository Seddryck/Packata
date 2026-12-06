using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class CustomRenderSettings : ContractSourceSettings
{
    [CommandOption("--asset <ID>")]
    [Description("Exact name of the contract asset to render (required).")]
    public required string Asset { get; init; }

    [CommandOption("--renderer <TYPE>")]
    [Description("Renderer as 'TypeName, AssemblyName' in the contract's plugins directory (required).")]
    public required string Renderer { get; init; }

    [CommandOption("--dialect <ID>")]
    [Description("Dialect identifier passed to the renderer (required).")]
    public required string Dialect { get; init; }

    [CommandOption("-o|--output <PATH>")]
    [Description("Write to a new file instead of stdout. Existing files are protected.")]
    public string? Output { get; init; }

    internal string[] RendererParts => Renderer.Split(',', StringSplitOptions.TrimEntries);

    public override ValidationResult Validate()
    {
        var source = base.Validate();
        if (!source.Successful) return source;
        if (string.IsNullOrWhiteSpace(Asset)) return ValidationResult.Error("--asset is required.");
        if (string.IsNullOrWhiteSpace(Renderer)) return ValidationResult.Error("--renderer is required.");
        if (RendererParts is not [var type, var assembly] || type.Length == 0 || assembly.Length == 0
            || assembly.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || assembly.Any(char.IsControl))
            return ValidationResult.Error("--renderer must be 'TypeName, AssemblyName' with a simple assembly name.");
        if (string.IsNullOrWhiteSpace(Dialect)) return ValidationResult.Error("--dialect is required.");
        return OptionValidation.Output(Output);
    }
}
