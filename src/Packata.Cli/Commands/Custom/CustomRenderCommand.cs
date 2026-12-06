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
            if (!IsLocalDocument(settings.Source))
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
            var renderer = LoadRenderer(pluginPath, parts[0]);
            var text = Render(renderer, asset, new RenderOptions(settings.Dialect));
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

    private static bool IsLocalDocument(string source)
    {
        var uri = Uri.TryCreate(source, UriKind.Absolute, out var absolute)
            ? absolute : new Uri(Path.GetFullPath(source));
        return uri.IsFile && !ContractSource.IsArchive(source);
    }

    private static ICustomRenderer LoadRenderer(string pluginPath, string typeName)
    {
        try
        {
            var loadContext = new RendererLoadContext(pluginPath);
            var type = loadContext.LoadFromAssemblyPath(pluginPath).GetType(typeName);
            if (type is null)
                throw new ContractOperationException("CLIRENDER003", "$", $"Renderer type '{typeName}' was not found in '{Path.GetFileName(pluginPath)}'.");
            if (type is not { IsClass: true, IsVisible: true, IsAbstract: false, ContainsGenericParameters: false }
                || !typeof(ICustomRenderer).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is not { } constructor)
                throw new ContractOperationException("CLIRENDER004", "$", "The renderer must be a public, concrete class implementing ICustomRenderer with a public parameterless constructor.");

            return (ICustomRenderer)constructor.Invoke(null);
        }
        catch (TargetInvocationException)
        {
            throw new ContractOperationException("CLIRENDER005", "$", "The renderer's constructor failed.");
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or ContractOperationException))
        {
            throw new ContractOperationException("CLIRENDER006", "$", "Unable to load the renderer DLL or its dependencies. Check the plugin files and .NET compatibility.");
        }
    }

    private static string Render(ICustomRenderer renderer, DataAsset asset, RenderOptions options)
    {
        string? text;
        try
        {
            text = renderer.Render(asset, options);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new ContractOperationException("CLIRENDER007", "$", "The renderer failed while rendering the selected asset. Check the renderer and its dependencies.");
        }

        return text ?? throw new ContractOperationException("CLIRENDER007", "$", "The renderer returned null instead of text.");
    }

    private static int Error(string code, string message, int exitCode)
    {
        CommandOutput.Diagnostic(new(code, MappingSeverity.Error, "$", message));
        return exitCode;
    }
}
