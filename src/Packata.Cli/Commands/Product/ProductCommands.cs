using System.ComponentModel;
using Packata.Application.Products;
using Packata.Application.Validation;
using Packata.Core.Products;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal static class ProductCommands
{
    internal static void Configure(IConfigurator configuration) => configuration.AddBranch("product", branch =>
    {
        branch.SetDescription("Validate, inspect, resolve and operate ODPS data products.");
        branch.AddCommand<ProductValidateCommand>("validate").WithDescription("Validate an ODPS document.");
        branch.AddCommand<ProductInspectCommand>("inspect").WithDescription("Inspect an ODPS document.");
        branch.AddCommand<ProductResolveCommand>("resolve").WithDescription("Resolve product port contracts.");
        branch.AddCommand<ProductServeCommand>("serve").WithDescription("Publish a selected output port over HTTP from local sources.");
        branch.AddCommand<ProductPreviewCommand>("preview").WithDescription("Preview an output asset locally or read its published API with --remote.");
    });
}

internal class ProductSettings : PresentationSettings
{
    [CommandArgument(0, "<SOURCE>")]
    [Description("ODPS YAML or JSON file.")]
    public string Source { get; init; } = "";

    internal bool Json => OutputFormat == "json";
}

internal sealed class ProductResolveSettings : ProductSettings
{
    [CommandOption("--contract <ID=PATH>")]
    [Description("Contract ID or ID@version and relative ODCS document path. Repeat for each contract.")]
    public string[] Contracts { get; init; } = [];

    [CommandOption("--direction <DIRECTION>")]
    [Description("Select an input or output port.")]
    public string? Direction { get; init; }

    [CommandOption("--port <NAME>")]
    [Description("Select a port by name.")]
    public string? Port { get; init; }

    [CommandOption("--port-id <ID>")]
    [Description("Select a port by its declared ID.")]
    public string? PortId { get; init; }

    [CommandOption("--port-version <VERSION>")]
    [Description("Select a specific port version.")]
    public string? PortVersion { get; init; }

    public override ValidationResult Validate()
    {
        var result = base.Validate();
        if (!result.Successful) return result;
        if (Direction is null && Port is null && PortId is null && PortVersion is null) return ValidationResult.Success();
        return Direction is "input" or "output" && (Port is null) != (PortId is null)
            ? ValidationResult.Success()
            : ValidationResult.Error("Select --direction input|output and exactly one of --port or --port-id.");
    }
}

internal sealed class ProductValidateCommand : AsyncCommand<ProductSettings>
{
    public override Task<int> ExecuteAsync(CommandContext context, ProductSettings settings, CancellationToken cancellationToken)
        => ValidateCommand.RunValidationAsync(settings.Source, settings.OutputFormat, settings.Output,
            DescriptorValidation.DefaultLayers, async () =>
            {
                var text = await File.ReadAllTextAsync(settings.Source, cancellationToken).ConfigureAwait(false);
                return DescriptorValidation.Validate(text, "odps", cancellationToken: cancellationToken);
            }, "Data product");
}

internal sealed class ProductInspectCommand : AsyncCommand<ProductSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ProductSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var result = ProductDocumentService.Inspect(await File.ReadAllTextAsync(settings.Source, cancellationToken), cancellationToken);
            using var output = new OutputDestination(settings.Output);
            if (settings.Json)
            {
                output.Writer.WriteLine(CommandOutput.RedactedJson(new { result.Valid, Product = Summary(result.Product), result.Diagnostics }));
            }
            else
            {
                foreach (var diagnostic in result.Diagnostics) CommandOutput.Diagnostic(diagnostic);
                if (result.Product is not null) WriteProduct(output.Writer, result.Product);
            }
            output.Commit();
            return result.Valid ? ExitCodes.Success : ExitCodes.InvalidDocument;
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(exception));
            return CommandOutput.FailureExitCode(exception);
        }
    }

    internal static void WriteProduct(TextWriter writer, DataProduct product)
    {
        writer.WriteLine(CommandOutput.Redact($"{product.Identity.Name ?? product.Identity.Id} ({product.Identity.Version ?? "unversioned"})"));
        foreach (var port in product.Ports)
        {
            var reference = port.Contract is null ? "no contract reference" : $"contract {port.Contract.Id}";
            writer.WriteLine(CommandOutput.Redact($"{port.Direction}: {port.Name} [{port.Version ?? "unversioned"}] - {reference}"));
        }
        foreach (var port in product.ManagementPorts)
            writer.WriteLine(CommandOutput.Redact($"Management: {port.Name} [{port.Content}]"));
    }

    internal static object? Summary(DataProduct? product) => product is null ? null : new
    {
        product.Identity,
        product.Metadata,
        product.Ownership,
        Ports = product.Ports.Select(port => new { port.Name, port.Id, port.Version, port.Direction, port.Contract, port.Dependencies, port.Deprecated, port.Description, port.Type,
            Software = port.Software.Select(item => new { item.Id, item.Type, item.Url }) }),
        ManagementPorts = product.ManagementPorts.Select(port => new { port.Name, port.Id, port.Content, port.Type, port.Url, port.Channel, port.Description, port.Deprecated })
    };
}

internal sealed class ProductResolveCommand : AsyncCommand<ProductResolveSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ProductResolveSettings settings, CancellationToken cancellationToken)
    {
        var locations = ParseLocations(settings.Contracts);
        var selection = settings.Direction is null ? null : new ProductPortSelection(
            settings.Direction == "input" ? PortDirection.Input : PortDirection.Output,
            settings.PortId, settings.Port, settings.PortVersion);
        try
        {
            var result = await ProductResolutionService.ResolveAsync(settings.Source, locations,
                selection: selection, cancellationToken: cancellationToken);
            WriteResult(settings, result);
            return result.Complete ? ExitCodes.Success : ExitCodes.InvalidDocument;
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(exception));
            return CommandOutput.FailureExitCode(exception);
        }
    }

    internal static IReadOnlyDictionary<string, string> ParseLocations(IEnumerable<string> bindings)
    {
        var locations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in bindings)
        {
            var parts = binding.Split('=', 2);
            if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace) || !locations.TryAdd(parts[0], parts[1]))
                throw new ArgumentException("Supply each contract binding once as ID=PATH or ID@version=PATH.");
        }
        return locations;
    }

    private static void WriteResult(ProductResolveSettings settings, ProductResolutionResult result)
    {
        using var output = new OutputDestination(settings.Output);
        if (settings.Json)
            WriteJson(output.Writer, result);
        else
            WriteText(output.Writer, result);
        output.Commit();
    }

    private static void WriteJson(TextWriter writer, ProductResolutionResult result)
    {
        var summary = new
        {
            result.Complete,
            Product = ProductInspectCommand.Summary(result.Product),
            Ports = result.Ports.Select(port => new
            {
                port.Port.Name, port.Port.Direction, port.Port.Version,
                Contract = port.Contract?.Contract.Identity,
                Assets = port.Contract?.Contract.Assets.Select(asset => new { asset.Id, asset.Name }),
                Dependencies = port.Dependencies.Select(dependency => dependency.Contract.Identity)
            }),
            result.Diagnostics
        };
        writer.WriteLine(CommandOutput.RedactedJson(summary));
    }

    private static void WriteText(TextWriter writer, ProductResolutionResult result)
    {
        foreach (var diagnostic in result.Diagnostics) CommandOutput.Diagnostic(diagnostic);
        foreach (var port in result.Ports)
        {
            var state = port.Contract is not null ? $"resolved {port.Contract.Contract.Assets.Count} assets" :
                port.Port.Contract is null ? "no contract reference" : "unresolved";
            writer.WriteLine(CommandOutput.Redact($"{port.Port.Direction}: {port.Port.Name} [{port.Port.Version ?? "unversioned"}] - {state}"));
        }
        writer.WriteLine(result.Complete ? "Product resolution complete." : "Product resolution incomplete.");
    }
}
