using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal static class CliApplication
{
    private static int HandleInvocation(string[] args, Exception exception)
    {
        if (args.FirstOrDefault() == "lineage")
        {
            if (exception is OperationCanceledException) return ExitCodes.Cancelled;
            Console.Error.WriteLine("CLI002 Error: Invalid lineage invocation. Run packata lineage export --help for usage.");
            return ExitCodes.Invocation;
        }
        if (args.Take(2).SequenceEqual(new[] { "contract", "provision" }))
        {
            if (exception is OperationCanceledException) return ExitCodes.Cancelled;
            Console.Error.WriteLine("CLI002 Error: Invalid provisioning invocation. Run packata contract provision --help for usage.");
            return ExitCodes.Invocation;
        }
        if (args.FirstOrDefault() == "schema" && args.ElementAtOrDefault(1) is "export" or "generate")
        {
            CliErrorHandler.Invocation(exception);
            Console.Error.WriteLine("Use schema export --output-format <format> for documents, or schema generate --target <target> --language <language> (or --template <path>) for code. DDL uses --target ddl --dialect <id>.");
            return ExitCodes.Invocation;
        }
        if (args.FirstOrDefault() == "quality")
        {
            CliErrorHandler.Invocation(exception);
            return 2;
        }
        if (args.Take(2).SequenceEqual(new[] { "contract", "satisfies" }))
        {
            if (args.Contains("--quiet")) return 2;
            CliErrorHandler.Invocation(exception, detail => SatisfiesInvocationFailure.Write(args, detail));
            return 2;
        }
        return CliErrorHandler.Invocation(exception, detail => CompareInvocationFailure.Write(args, detail));
    }
    internal static int Run(string[] args, CancellationToken cancellationToken)
    {
        if (args.FirstOrDefault() == "export" || (args.FirstOrDefault() == "schema" && args.Any(a => new[] { "--record", "--datatable", "--polars", "--pyspark", "--arrow", "--dataframe", "--idataview", "--ddl", "--json-schema", "--spark-json", "--avro", "--format", "--dataset" }.Contains(a.Split('=')[0]))))
        {
            Console.Error.WriteLine("Removed schema syntax. Use schema export --output-format <format> or schema generate --target <target> --language <language>; use --asset for selection.");
            return ExitCodes.Invocation;
        }
        if (args.Length == 1 && args[0] is "contract" or "data" or "schema" or "config" or "connector" or "dialect" or "quality" or "sla" or "custom" or "product") args = [args[0], "--help"];
        var app = new CommandApp<RootCommand>();
        app.Configure(configuration =>
        {
            if (args.FirstOrDefault() is "schema" or "sla" or "custom" or "product"
                || args.Take(2).SequenceEqual(new[] { "contract", "provision" })) configuration.UseStrictParsing();
            configuration.SetApplicationName("packata");
            configuration.SetApplicationVersion(ApplicationVersion.Value);
            configuration.ConfigureConsole(AnsiConsole.Create(new AnsiConsoleSettings
            {
                Ansi = Console.IsOutputRedirected ? AnsiSupport.No : AnsiSupport.Detect,
                Enrichment = new ProfileEnrichment { UseDefaultEnrichers = !Console.IsOutputRedirected }
            }));
            configuration.CancellationExitCode(args.FirstOrDefault() == "quality" || args.Take(2).SequenceEqual(new[] { "contract", "satisfies" }) ? 2 : ExitCodes.Cancelled);
            configuration.SetExceptionHandler((exception, _) => HandleInvocation(args, exception));
            ContractCommands.Configure(configuration);
            ProductCommands.Configure(configuration);
            DialectCommands.Configure(configuration);
            LineageCommands.Configure(configuration);
            configuration.AddBranch("custom", custom =>
            {
                custom.SetDescription("Run project-defined extensions.");
                custom.AddCommand<CustomRenderCommand>("render")
                    .WithDescription("Render a contract asset with a local .NET plugin.")
                    .WithExample("custom", "render", "contract.yaml", "--asset", "sensor_readings",
                        "--renderer", "\"DemoTs.Views.TimeSeriesView, DemoTs.Views\"", "--dialect", "duckdb");
            });
            DataCommands.Configure(configuration);
            QualityCommands.Configure(configuration);
            SlaCheckCommand.Configure(configuration);
            configuration.AddCommand<InferCommand>("infer")
                .WithDescription("Alias for schema infer, including JSON Schema inference.")
                .WithExample(["infer", "datapackage.json", "--asset", "customers"]);
            SchemaCommands.Configure(configuration);
            ConfigCommands.Configure(configuration);
            ConnectorCommandRegistration.Configure(configuration);
        });

        return app.Run(args, cancellationToken);
    }
}
