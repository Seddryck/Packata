using System.Reflection;
using System.Runtime.Loader;
using Packata.Core.Rendering;

namespace Packata.Cli;

internal sealed class RendererLoadContext(string pluginPath) : AssemblyLoadContext
{
    private static readonly Assembly SharedAssembly = typeof(ICustomRenderer).Assembly;
    private readonly AssemblyDependencyResolver _resolver = new(pluginPath);
    private readonly string _directory = Path.GetDirectoryName(pluginPath)!;

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (string.Equals(assemblyName.Name, SharedAssembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
            return SharedAssembly;

        if (_resolver.ResolveAssemblyToPath(assemblyName) is { } path)
            return LoadFromAssemblyPath(path);

        var sibling = Path.Combine(_directory, assemblyName.Name + ".dll");
        return File.Exists(sibling) ? LoadFromAssemblyPath(sibling) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) =>
        _resolver.ResolveUnmanagedDllToPath(unmanagedDllName) is { } path
            ? LoadUnmanagedDllFromPath(path)
            : IntPtr.Zero;
}
