using System.Reflection;
using System.Text;
using Packata.Core.Contracts;
using Packata.Core.Rendering;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class CustomRenderCommand : AsyncCommand<CustomRenderSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, CustomRenderSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            var uri = Uri.TryCreate(settings.Source, UriKind.Absolute, out var absolute)
                ? absolute : new Uri(Path.GetFullPath(settings.Source));
            if (!uri.IsFile || ContractSource.IsArchive(settings.Source))
                return Error("CLIRENDER001", "Custom rendering requires a local contract document file.", ExitCodes.Invocation);

            using var source = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken);
            var mapped = ContractSelection.Map(source, cancellationToken);
            foreach (var diagnostic in mapped.Diagnostics) CommandOutput.Diagnostic(diagnostic);
            if (!mapped.IsSuccessful) return ExitCodes.InvalidDocument;

            var asset = ContractSelection.Asset(mapped.RequireValue(), settings.Asset);
            var parts = settings.RendererParts;
            var pluginPath = Path.Combine(source.BaseUri.LocalPath, "plugins", parts[1] + ".dll");
            if (!File.Exists(pluginPath))
                return Error("CLIRENDER002", $"Renderer DLL '{parts[1]}.dll' was not found in the contract's plugins directory.", ExitCodes.Io);

            cancellationToken.ThrowIfCancellationRequested();
            ICustomRenderer renderer;
            try
            {
                var loadContext = new RendererLoadContext(pluginPath);
                var type = loadContext.LoadFromAssemblyPath(pluginPath).GetType(parts[0]);
                if (type is null)
                    return Error("CLIRENDER003", $"Renderer type '{parts[0]}' was not found in '{parts[1]}.dll'.");
                if (!type.IsClass || !type.IsVisible || type.IsAbstract || type.ContainsGenericParameters
                    || !typeof(ICustomRenderer).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is not { } constructor)
                    return Error("CLIRENDER004", "The renderer must be a public, concrete class implementing ICustomRenderer with a public parameterless constructor.");

                renderer = (ICustomRenderer)constructor.Invoke(null);
            }
            catch (TargetInvocationException)
            {
                return Error("CLIRENDER005", "The renderer's constructor failed.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Error("CLIRENDER006", "Unable to load the renderer DLL or its dependencies. Check the plugin files and .NET compatibility.");
            }

            string? text;
            try
            {
                text = renderer.Render(asset, new RenderOptions(settings.Dialect));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return Error("CLIRENDER007", "The renderer failed while rendering the selected asset. Check the renderer and its dependencies.");
            }

            if (text is null) return Error("CLIRENDER007", "The renderer returned null instead of text.");
            cancellationToken.ThrowIfCancellationRequested();
            if (settings.Output is null) Console.Write(text);
            else ContractDocumentWriter.WriteBytes(settings.Output, Encoding.UTF8.GetBytes(text), cancellationToken);
            return ExitCodes.Success;
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(exception));
            return CommandOutput.FailureExitCode(exception);
        }
    }

    private static int Error(string code, string message, int exitCode = ExitCodes.InvalidDocument)
    {
        CommandOutput.Diagnostic(new(code, MappingSeverity.Error, "$", message));
        return exitCode;
    }
}
