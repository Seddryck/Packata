using Spectre.Console.Cli;

namespace Packata.Cli;

internal static class SchemaCommands
{
    public static void Configure(IConfigurator configuration)
    {
        configuration.AddBranch("schema", schema =>
        {
            schema.SetDescription("Infer and export resource structure from contract assets.");
            schema.AddCommand<ExportCommand>("export")
                .WithDescription("Export a machine-readable schema document.")
                .WithExample(["schema", "export", "sales.odcs.yaml", "--output-format", "json-schema", "--asset", "orders"]);
            schema.AddCommand<GenerateCommand>("generate").WithDescription("Generate source code or DDL from schema metadata.");
            schema.AddCommand<InferCommand>("infer")
                .WithDescription("Infer fields from a file, database object, contract asset, or JSON Schema document.")
                .WithExample(["schema", "infer", "datapackage.json", "--asset", "customers"])
                .WithExample(["schema", "infer", "--file", "customers.csv", "--header", "present"])
                .WithExample(["schema", "infer", "--table", "customers", "--connection-env", "WAREHOUSE_URL"])
                .WithExample(["schema", "infer", "customers.schema.json", "--input-format", "json-schema"]);
        });
    }
}
