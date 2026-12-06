using System.Runtime.Loader;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Rendering;

namespace Packata.Cli.Testing;

public class CustomRenderCommandTests
{
    private const string Contract = """
        apiVersion: v3.2.0
        kind: DataContract
        id: sensor-contract
        schema:
          - name: other
          - name: sensor_readings
            customProperties:
              - {property: measurement, value: temperature}
        """;

    [Test]
    public async Task Renders_selected_asset_and_loads_sibling_dependencies_from_the_contract_directory()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("nested/contract.yaml", Contract);
        CopyPlugin(workspace);
        string[] args = ["custom", "render", "nested/contract.yaml", "--asset", "sensor_readings",
            "--renderer", Selector(typeof(TestRenderer).FullName!), "--dialect", "duckdb"];

        var stdout = await workspace.RunInWorkspace(args);
        Assert.That(stdout.ExitCode, Is.Zero, stdout.Error);
        const string expected = "duckdb:sensor_readings:temperature";
        Assert.That(stdout.Output, Is.EqualTo(expected));

        var file = await workspace.RunInWorkspace([.. args, "--output", "result.sql"]);
        Assert.That(file.ExitCode, Is.Zero, file.Error);
        Assert.That(file.Output, Is.Empty);
        var output = Path.Combine(workspace.Path, "result.sql");
        Assert.That(File.ReadAllText(output), Is.EqualTo(expected));

        var repeat = await workspace.RunInWorkspace([.. args, "--output", "result.sql"]);
        Assert.That(repeat.ExitCode, Is.EqualTo(3), repeat.Error);
        Assert.That(File.ReadAllText(output), Is.EqualTo(expected));
    }

    [TestCase("missing-dll", "CLIRENDER002", "Renderer DLL")]
    [TestCase("missing-type", "CLIRENDER003", "Renderer type")]
    [TestCase("incompatible", "CLIRENDER004", "implementing ICustomRenderer")]
    [TestCase("no-default-constructor", "CLIRENDER004", "public parameterless constructor")]
    [TestCase("renderer-failure", "CLIRENDER007", "failed while rendering")]
    public async Task Renderer_errors_use_stderr_and_leave_no_output(string failure, string code, string message)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("nested/contract.yaml", Contract);
        CopyPlugin(workspace);
        var output = Path.Combine(workspace.Path, "result.sql");
        var selector = failure switch
        {
            "missing-dll" => "Demo.Views.Renderer, Missing.Renderer",
            "missing-type" => Selector("Demo.Views.Missing"),
            "incompatible" => Selector(typeof(CustomRenderCommandTests).FullName!),
            "no-default-constructor" => Selector(typeof(NonDefaultRenderer).FullName!),
            _ => Selector(typeof(FailingRenderer).FullName!)
        };

        var result = await workspace.RunInWorkspace("custom", "render", source, "--asset", "sensor_readings",
            "--renderer", selector, "--dialect", "duckdb", "--output", output);
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Error, Does.Contain(code).And.Contain(message));
        Assert.That(result.Output, Is.Empty);
        Assert.That(File.Exists(output), Is.False);
    }

    [TestCase("Demo.Views.Renderer")]
    [TestCase("Demo.Views.Renderer, ../Outside")]
    [TestCase(@"Demo.Views.Renderer, ..\Outside")]
    public async Task Requires_a_type_and_simple_assembly_name(string selector)
    {
        var result = await CliWorkspace.Run("custom", "render", "missing.yaml", "--asset", "sensor_readings",
            "--renderer", selector, "--dialect", "duckdb");
        Assert.That(result.ExitCode, Is.EqualTo(2), result.Error);
        Assert.That(result.Error, Does.Contain("TypeName, AssemblyName"));
    }

    private static string Selector(string type) => $"{type}, {typeof(TestRenderer).Assembly.GetName().Name}";

    private static void CopyPlugin(CliWorkspace workspace)
    {
        var directory = Directory.CreateDirectory(Path.Combine(workspace.Path, "nested", "plugins")).FullName;
        foreach (var assembly in new[] { typeof(TestRenderer).Assembly, typeof(Moq.Mock).Assembly, typeof(ICustomRenderer).Assembly })
            File.Copy(assembly.Location, Path.Combine(directory, Path.GetFileName(assembly.Location)));
    }

    public sealed class TestRenderer : ICustomRenderer
    {
        public string Render(DataAsset asset, RenderOptions options)
        {
            if (AssemblyLoadContext.GetLoadContext(typeof(Moq.Mock).Assembly) != AssemblyLoadContext.GetLoadContext(GetType().Assembly))
                throw new InvalidOperationException("The private dependency must load in the plugin context.");

            var properties = (IEnumerable<Dictionary<string, object?>>)asset.Extensions["odcs"]["customProperties"]!;
            var measurement = properties.Single(property => Equals(property["property"], "measurement"))["value"];
            return $"{options.Dialect}:{asset.Id}:{measurement}";
        }
    }

    public sealed class NonDefaultRenderer(string text) : ICustomRenderer
    {
        public string Render(DataAsset asset, RenderOptions options) => text;
    }

    public sealed class FailingRenderer : ICustomRenderer
    {
        public string Render(DataAsset asset, RenderOptions options) => throw new InvalidOperationException();
    }
}
