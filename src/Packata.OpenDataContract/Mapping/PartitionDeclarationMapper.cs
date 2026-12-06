using Packata.Core.Contracts;

namespace Packata.OpenDataContract.Mapping;

internal static class PartitionDeclarationMapper
{
    public static (IReadOnlyList<string> Keys, PartitionLayout? Layout) Map(
        SchemaObject schema, IReadOnlyList<SchemaProperty> rowProperties, int endpointCount,
        ICollection<MappingDiagnostic> diagnostics)
    {
        var keys = rowProperties.Where(property => property.Partitioned == true).ToArray();
        var positions = keys.Where(key => key.PartitionKeyPosition is > 0)
            .ToLookup(key => key.PartitionKeyPosition!.Value);
        foreach (var property in schema.Properties)
        {
            var path = $"schema/{schema.Name}/properties/{property.Name}";
            if (property.Partitioned == true && property.SemanticType == "measure")
                Report(diagnostics, path + "/partitioned", "A partition key must be a row field.");

            var position = property.PartitionKeyPosition;
            if (position is null or -1) continue; // ODCS uses -1 for an unspecified position.
            if (position <= 0 || property.Partitioned != true)
            {
                Report(diagnostics, path + "/partitionKeyPosition",
                    "A partition key position must be a positive integer on a property with partitioned: true.");
            }
            else if (positions[position.Value].Count() > 1)
            {
                Report(diagnostics, path + "/partitionKeyPosition", $"Partition key position {position} must be unique.");
            }
        }

        var orderedKeys = keys
            .OrderBy(key => key.PartitionKeyPosition is int position && position > 0 && positions[position].Count() == 1
                ? position : long.MaxValue)
            .Select(key => key.Name)
            .ToArray();
        var layout = MapLayout(schema, keys.Length, positions, endpointCount, diagnostics);
        return (orderedKeys, layout);
    }

    private static PartitionLayout? MapLayout(SchemaObject schema, int keyCount,
        ILookup<int, SchemaProperty> positions, int endpointCount, ICollection<MappingDiagnostic> diagnostics)
    {
        var declarations = schema.CustomProperties.Select((property, index) => (property, index))
            .Where(item => item.property.Property == "partitionLayout").ToArray();
        if (declarations.Length == 0) return null;

        var path = $"schema/{schema.Name}/customProperties/{declarations[0].index}/value";
        if (declarations.Length > 1)
        {
            Report(diagnostics, path, "Declare partitionLayout only once per schema object.");
            return null;
        }

        var layout = declarations[0].property.ReadMappingValue() switch
        {
            "hive" => PartitionLayout.Hive,
            "positional" => PartitionLayout.Positional,
            _ => (PartitionLayout?)null
        };
        if (layout is null)
            Report(diagnostics, path, "partitionLayout must be 'hive' or 'positional'.");
        else if (keyCount == 0)
            Report(diagnostics, path, "partitionLayout requires at least one row field with partitioned: true.");
        else if (layout == PartitionLayout.Positional &&
                 (positions.Count != keyCount || positions.Any(group => group.Key > keyCount)))
            Report(diagnostics, path, "Positional layout requires unique, contiguous partitionKeyPosition values starting at 1 for all partition keys.");
        else if (endpointCount == 0)
            Report(diagnostics, path, "partitionLayout requires a resolved endpoint binding. Configure a server that can be unambiguously assigned to this schema object.", MappingSeverity.Warning);
        else
            return layout;

        return null;
    }

    private static void Report(ICollection<MappingDiagnostic> diagnostics, string path, string message,
        MappingSeverity severity = MappingSeverity.Error) =>
        diagnostics.Add(new("ODCS_PARTITION", severity, path, message));
}
