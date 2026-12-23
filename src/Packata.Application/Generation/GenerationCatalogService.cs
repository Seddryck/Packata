using Didot.Core;

namespace Packata.Application.Generation;

public static class GenerationCatalogService
{
    private const string PythonLanguage = "python";
    private const string PythonRepresentation = "Python";
    private static readonly string[] PythonOptions = ["asset", "output", "type-name"];
    public static GenerationCatalog Catalog { get; } = new(1, 1,
    [
        new("ddl", "SQL DDL", "", "", "sql", false, "Metadata-only SQL; unsupported constraints are reported. Foreign keys outside a selection are errors.",
            Category: "table-definition", Representation: "SQL", Extension: ".sql", ApplicableOptions: ["asset", "dialect", "output", "constraints", "no-descriptions"],
            Dialects: Packata.Provisioners.Database.OfflineSqlDialects.Catalog.Select(d => new SchemaDialect(d.Id, d.Label)).ToArray(), WholeContract: true),
        new("avro", "Avro", "", "", "json", false, "Avro 1.12; compatible string enums, null-first unions, decimal bytes; other constraints are descriptive metadata.",
            "export", "schema-document", "JSON", ".avsc", ["asset", "output", "profile", "schema-name", "schema-namespace"], ["hudi"]),
        new("avro-idl", "Avro IDL", "", "", "plaintext", false, "Apache Avro 1.12+ schema IDL; the same Avro projection and metadata as JSON .avsc.",
            "export", "schema-document", "text", ".avdl", ["asset", "output", "schema-name", "schema-namespace"], []),
        new("spark-json", "Spark JSON", "", "", "json", false, "Spark 3.x StructType JSON; decimal precision is limited to 38; constraints are descriptive field metadata.",
            "export", "schema-document", "JSON", ".spark.schema.json", ["asset", "output", "profile"], ["delta"]),
        new("iceberg-json", "Iceberg JSON", "", "", "json", false, "Iceberg spec v2 / Java 1.9.2 SchemaParser; fresh schema IDs only; no existing-table evolution.",
            "export", "schema-document", "JSON", ".iceberg.schema.json", ["asset", "output"], []),
        new("paimon-json", "Paimon JSON", "", "", "json", false, "Paimon 1.2.0 schema format 3; fresh schema revision only; storage options require runtime configuration.",
            "export", "schema-document", "JSON", ".paimon.schema.json", ["asset", "output"], []),
        new("arrow-ipc", "Arrow IPC", "", "", "binary", false, "One encapsulated Arrow IPC Schema message; constraints require separate validation.",
            "export", "schema-document", "binary", ".schema.ipc", ["asset", "output"], []),
        new("json-schema", "JSON Schema", "", "", "json", false, "Draft 2020-12; preserves canonical JSON Schema semantics.",
            "export", "schema-document", "JSON", ".schema.json", ["asset"], []),
        new("linkml", "LinkML", "", "", "yaml", false, "LinkML schema; supported canonical constraints and inline classes.",
            "export", "schema-document", "YAML", ".linkml.yaml", ["asset", "output", "schema-name", "schema-namespace", "profile"], ["json"]),
        new("record", "C# record", "csharp-record", "scriban", "csharp", true,
            "C# 11 required properties and nullable annotations describe initialization; they do not validate dataset values."),
        new("class", "C# class", "csharp-class", "scriban", "csharp", true,
            "C# 11/.NET 8+; OptionalValue<T> distinguishes absence from null. Annotations do not validate values."),
        new("class", "Python class", "python-class", "scriban", PythonLanguage, false,
            "Python 3.10+; keyword-only initialization and UNSET distinguish absence from null; annotations do not validate values.",
            Representation: PythonRepresentation, Extension: ".py", ApplicableOptions: PythonOptions),
        new("dataclass", "Python dataclass", "python-dataclass", "scriban", PythonLanguage, false,
            "Python 3.10+ standard library; keyword-only fields and UNSET; annotations do not validate values.",
            Representation: PythonRepresentation, Extension: ".py", ApplicableOptions: PythonOptions),
        new("pydantic", "Pydantic model", "python-pydantic", "scriban", PythonLanguage, false,
            "Python 3.10+, Pydantic 2; strict validation. Optional non-nullable fields are rejected; use model_fields_set to inspect presence.",
            Representation: PythonRepresentation, Extension: ".py", ApplicableOptions: PythonOptions),
        new("datatable", "DataTable", "csharp-datatable", "scriban", "csharp", true,
            "AllowDBNull is enforced; requiredness, constraints, categories and parameters are retained as metadata."),
        new("polars", "Polars.NET", "csharp-polars", "scriban", "csharp", true,
            "Polars.NET 1.0.1; schema types do not enforce field requiredness, nullability or contract quality rules."),
        new("pyspark", "PySpark Schema", "python-pyspark", "scriban", PythonLanguage, false,
            "PySpark 3.5+; shares Spark JSON semantics and metadata; presence and constraints require separate validation.",
            Representation: PythonRepresentation, Extension: ".py", ApplicableOptions: PythonOptions),
        new("dotnet-dataframe", "DataFrame", "csharp-dataframe", "scriban", "csharp", true,
            "Microsoft.Data.Analysis 0.21.1; empty typed scalar columns; nulls are supported but requiredness and constraints need separate validation."),
        new("idataview", "ML.NET Schema", "csharp-idataview", "scriban", "csharp", true,
            "Microsoft.ML.DataView 3.0.1; scalar, vector and explicit unsigned key types; missing-value semantics differ from nullable values."),
        new("arrow", "Arrow Schema (C#)", "csharp-arrow", "scriban", "csharp", true,
            "Apache.Arrow 23.0.0; presence, uniqueness and quality rules require separate validation."),
        new("arrow", "Arrow Schema (Python)", "python-arrow", "scriban", PythonLanguage, false,
            "Python 3.10+ and PyArrow 23+; presence, uniqueness and quality rules require separate validation.",
            Representation: PythonRepresentation, Extension: ".py", ApplicableOptions: PythonOptions)
    ], ["csharp-record", "csharp-class", "python-class", "python-dataclass", "python-pydantic", "csharp-datatable", "csharp-polars", "csharp-arrow", "python-arrow", "python-pyspark", "csharp-dataframe", "csharp-idataview"],
    TemplateEngineFactory.Default.AllSupportedExtensions().Select(s => s.TrimStart('.')).Order().ToArray(), "scriban",
    ["Generation reads descriptor metadata only; it never reads rows, compiles or executes generated code.",
     "Didot rendering is synchronous and cannot be interrupted once entered; cancelled results are discarded.",
     "Only the supplied template is available; filesystem/network includes are not registered."]);

    internal static string Engine(TemplateInput template, string? requested)
    {
        if (requested is not null)
        {
            var engine = requested.Trim().TrimStart('.').ToLowerInvariant();
            engine = engine switch { "handlebars" => "hbs", "dotliquid" => "liquid", "stringtemplate" => "st", "smartformat" => "smart", _ => engine };
            if (!TemplateEngineFactory.Default.Exists(engine)) throw new ArgumentException("Unknown Didot engine. Use an engine from the generation options catalog.");
            return engine;
        }
        var suffix = Path.GetExtension(template.Identity).ToLowerInvariant();
        return suffix.Length > 0 && TemplateEngineFactory.Default.Exists(suffix) ? suffix.TrimStart('.') : Catalog.DefaultEngine;
    }

    internal static TemplateInput BuiltIn(string target)
    {
        using var stream = typeof(GenerationCatalogService).Assembly.GetManifestResourceStream(
            $"Packata.Application.Generation.Templates.{target}.scriban")
            ?? throw new InvalidOperationException("Bundled generation template is missing.");
        using var reader = new StreamReader(stream);
        return new($"builtin:{target}:v1.scriban", reader.ReadToEnd(), 1);
    }
}
