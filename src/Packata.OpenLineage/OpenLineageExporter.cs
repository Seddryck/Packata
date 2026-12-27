using System.Text.Json.Nodes;
using Packata.Core.Contracts;

namespace Packata.OpenLineage;

public sealed record OpenLineageDataset(string Namespace, string Name);

public sealed record OpenLineageJob(string Namespace, string Name);

public sealed record OpenLineageExportOptions(
    OpenLineageJob Job,
    OpenLineageDataset Output,
    Uri Producer,
    DateTimeOffset EventTime,
    Func<LineageSource, OpenLineageDataset?> ResolveSource);

/// <summary>Exports declared field and dataset dependencies for one canonical asset.</summary>
public static class OpenLineageExporter
{
    private const string EventSchema = "https://openlineage.io/spec/2-0-2/OpenLineage.json#/$defs/JobEvent";
    private const string FacetSchema = "https://openlineage.io/spec/facets/1-2-0/ColumnLineageDatasetFacet.json#/$defs/ColumnLineageDatasetFacet";

    public static MappingResult<JsonObject> Export(DataAsset asset, OpenLineageExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(options);
        if (!ValidIdentity(options.Job.Namespace, options.Job.Name)
            || !ValidIdentity(options.Output.Namespace, options.Output.Name) || !PublicMetadata.IsProducer(options.Producer))
        {
            return MappingResult<JsonObject>.Failure(new MappingDiagnostic("OL001", MappingSeverity.Error, "$",
                "OpenLineage export requires public job and output identities and a safe absolute producer URI."));
        }

        const string path = "assets/lineage";
        if (asset.Lineage.Count == 0)
            return MappingResult<JsonObject>.Failure(new MappingDiagnostic("OL002", MappingSeverity.Error, path, "The asset declares no lineage."));

        var diagnostics = new List<MappingDiagnostic>();
        var datasets = new HashSet<OpenLineageDataset>();
        var fields = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lineage in asset.Lineage)
        {
            var target = string.Join('.', lineage.TargetPath);
            if (!PublicMetadata.IsIdentifier(target))
                return MappingResult<JsonObject>.Failure(UnsafeMetadata(path));
            if (!targets.Add(target))
            {
                return MappingResult<JsonObject>.Failure(new MappingDiagnostic("OL004", MappingSeverity.Error, path,
                    "Multiple lineage declarations resolve to the same output field."));
            }

            var inputFields = ResolveInputFields(lineage, options, datasets, diagnostics, path);
            if (inputFields is null)
                return new(null, diagnostics);
            if (inputFields.Count > 0)
                fields.Add(target, new JsonObject { ["inputFields"] = new JsonArray(inputFields.ToArray()) });
        }

        if (datasets.Count == 0)
        {
            diagnostics.Add(new("OL005", MappingSeverity.Error, path, "No source datasets could be exported."));
            return new(null, diagnostics);
        }

        return new(BuildEvent(options, datasets, fields), diagnostics);
    }

    private static MappingDiagnostic UnsafeMetadata(string path) =>
        new("OL006", MappingSeverity.Error, path, "Provide public dataset and field identifiers without connection or authorization details.");

    private static List<JsonNode?>? ResolveInputFields(FieldLineage lineage, OpenLineageExportOptions options,
        HashSet<OpenLineageDataset> datasets, List<MappingDiagnostic> diagnostics, string path)
    {
        var description = PublicMetadata.Description(lineage.Description ?? lineage.Logic ?? string.Empty);
        var inputFields = new List<JsonNode?>();
        var edges = new HashSet<(OpenLineageDataset Dataset, string Field)>();
        foreach (var source in lineage.Sources)
        {
            OpenLineageDataset? dataset;
            try
            {
                dataset = options.ResolveSource(source);
            }
            catch (Exception)
            {
                diagnostics.Add(new("OL007", MappingSeverity.Error, path, "Source dataset resolution failed."));
                return null;
            }

            if (dataset is null)
            {
                diagnostics.Add(new("OL003", MappingSeverity.Warning, path,
                    "No OpenLineage dataset identity could be resolved for a declared source."));
                continue;
            }

            if (!ValidIdentity(dataset.Namespace, dataset.Name) || source.Fields.Any(field => !PublicMetadata.IsIdentifier(field)))
            {
                diagnostics.Add(UnsafeMetadata(path));
                return null;
            }

            datasets.Add(dataset);
            foreach (var field in source.Fields.Where(field => edges.Add((dataset, field))))
                inputFields.Add(InputField(dataset, field, lineage.IsIdentity, description));
        }

        return inputFields;
    }

    private static JsonObject BuildEvent(OpenLineageExportOptions options, IEnumerable<OpenLineageDataset> datasets,
        Dictionary<string, JsonNode?> fields)
    {
        var output = Dataset(options.Output);
        if (fields.Count > 0)
        {
            output["facets"] = new JsonObject
            {
                ["columnLineage"] = new JsonObject
                {
                    ["_producer"] = options.Producer.AbsoluteUri,
                    ["_schemaURL"] = FacetSchema,
                    ["fields"] = new JsonObject(fields),
                },
            };
        }

        return new JsonObject
        {
            ["eventTime"] = options.EventTime.UtcDateTime,
            ["producer"] = options.Producer.AbsoluteUri,
            ["schemaURL"] = EventSchema,
            ["job"] = new JsonObject { ["namespace"] = options.Job.Namespace, ["name"] = options.Job.Name },
            ["inputs"] = new JsonArray(datasets.Select(Dataset).ToArray()),
            ["outputs"] = new JsonArray(output),
        };
    }

    private static bool ValidIdentity(string @namespace, string name)
        => PublicMetadata.IsIdentifier(@namespace) && PublicMetadata.IsIdentifier(name);

    private static JsonObject Dataset(OpenLineageDataset dataset) => new()
    {
        ["namespace"] = dataset.Namespace,
        ["name"] = dataset.Name,
    };

    private static JsonObject InputField(OpenLineageDataset dataset, string field, bool isIdentity, string description)
    {
        var input = Dataset(dataset);
        input["field"] = field;
        input["transformations"] = new JsonArray(new JsonObject
        {
            ["type"] = "DIRECT",
            ["subtype"] = isIdentity ? "IDENTITY" : "TRANSFORMATION",
            ["description"] = description,
            ["masking"] = false,
        });
        return input;
    }
}
