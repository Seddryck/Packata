using Packata.Application.Resolution;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Measurements;

namespace Packata.Application;

internal static class UnitConversionBinding
{
    internal static DataEndpointReadRequest SelectLocal(DataContract contract, DataAsset output, FieldLineage[] transforms, int? bindingIndex)
    {
        var resolved = transforms.Select(transform =>
        {
            if (!(transform.UnitConversion is not null || FieldLineage.IsUnitConversionLogic(transform.Logic)))
                {
                var sources = transform.Sources is [{ AssetId: { } sourceId }]
                    ? contract.Assets.Where(asset => asset.Id == sourceId).Take(2).ToArray() : [];
                if (sources is not [var physical] || physical.Schema is null || physical.Id == output.Id || physical.Lineage.Any(lineage => lineage.IsComputed))
                    throw Failure(output, transform, "Expressif transformations require one physical source asset.");
                return (Asset: physical, Lineage: transform);
            }
            var reference = RequireReference(output, transform);
            if (!reference.StartsWith('#')) throw Failure(output, transform, "Use a local property reference '#/schema/<id>/properties/<id>' or a relative contract file.");
            try
            {
                var (assetId, fieldId) = PropertyIds(output, transform, DefinitionLocator.FragmentSegments(reference[1..]));
                var source = contract.Assets.Where(asset => asset.StableId == assetId).Take(2).ToArray();
                if (source is not [var asset] || asset.Schema is null || (asset.Id != output.Id && asset.Lineage.Any(lineage => lineage.IsComputed)))
                    throw Failure(output, transform, "The stable schema ID must identify a unique physical source asset; cyclic projections are unsupported.");
                return (Asset: asset, Lineage: ResolveField(output, transform, asset, fieldId));
            }
            catch (DefinitionResolutionException error) { throw Failure(output, transform, error.Message); }
        }).ToArray();
        var source = resolved[0].Asset;
        if (resolved.Any(item => item.Asset != source)) throw Failure(output, transforms[0], "All computed properties must share one physical source asset.");
        return RequireDelimitedBinding(output, transforms[0], DataPreviewService.SelectBinding(contract, source, bindingIndex)) with
        {
            Schema = output.Schema,
            DerivedCsv = new(output with { Lineage = resolved.Select(item => item.Lineage).ToArray() }, PhysicalSchema(source, output))
        };
    }

    internal static DataEndpointReadRequest RequireDelimitedBinding(DataAsset output, FieldLineage transform, DataEndpointReadRequest request)
    {
        var format = new Packata.ResourceReaders.DataFormatResolver().Resolve(request.Endpoint).Name;
        if (request.Endpoint.Location is not PathLocation || (format is not ("csv" or "tsv" or "psv")
            && !(string.IsNullOrEmpty(format) && request.Endpoint.Format?.Options.ContainsKey("delimiter") == true)))
            throw Failure(output, transform, "Unit conversion requires an ordinary delimited CSV, TSV or PSV source binding.");
        return request;
    }
    private static DataSchema PhysicalSchema(DataAsset source, DataAsset output)
    {
        var schema = source.Schema!;
        if (source.Id != output.Id) return schema;
        return schema with { Fields = schema.Fields.Where(field => !source.Lineage.Any(lineage =>
            lineage.IsComputed && lineage.TargetPath is [var name] && name == (field.PhysicalName ?? field.Name))).ToArray() };
    }

    internal static string RequireReference(DataAsset output, FieldLineage transform)
    {
        if (transform.UnitConversion is null) throw Failure(output, transform, "Unsupported unit conversion syntax. Use ucum::unit-conversion.");
        return transform.Sources is [var source] ? source.Reference
            : throw Failure(output, transform, "Unit conversion requires exactly one source property reference.");
    }

    internal static (string AssetId, string FieldId) PropertyIds(DataAsset output, FieldLineage transform, IReadOnlyList<string> segments)
        => segments is ["schema", var assetId, "properties", var fieldId] ? (assetId, fieldId)
            : throw Failure(output, transform, "Use '#/schema/<stable-schema-id>/properties/<stable-property-id>'.");

    internal static FieldLineage ResolveField(DataAsset output, FieldLineage transform, DataAsset input, string id, bool external = false)
    {
        var matches = input.Schema!.Fields.Where(field => field.StableId == id).Take(2).ToArray();
        if (matches is not [var field]) throw Failure(output, transform, $"Source property ID '{id}' is unresolved or ambiguous.");
        if (input.Lineage.Any(lineage => lineage.IsComputed && lineage.TargetPath is [var fieldName]
            && fieldName == (field.PhysicalName ?? field.Name)))
            throw Failure(output, transform, $"Source property ID '{id}' is computed. Cyclic and chained projections are unsupported.");
        var target = transform.TargetPath is [var name]
            ? output.Schema?.Fields.Where(field => (field.PhysicalName ?? field.Name) == name).Take(2).ToArray() : null;
        if (target is not [var outputField] || field.LogicalType is not ("number" or "integer" or "decimal" or "float")
            || outputField.LogicalType is not ("number" or "integer" or "decimal" or "float"))
            throw Failure(output, transform, "Unit conversion requires a numeric source and target property.");
        if (field.Measurement?.Unit is null || outputField.Measurement?.Unit is null)
            throw Failure(output, transform, $"Source property '{id}' and target property '{outputField.StableId ?? outputField.Name}' must both declare UCUM units.");
        try
        {
            var plan = UcumMeasurementService.Bind(field.Measurement, outputField.Measurement);
            return transform with
            {
                Sources = [transform.Sources[0] with { AssetId = external ? null : input.Id, Fields = [field.PhysicalName ?? field.Name] }],
                UnitConversion = transform.UnitConversion! with { Plan = plan },
                IsIdentity = plan == new UnitConversionPlan(1, 0),
            };
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException)
        {
            throw Failure(output, transform, $"Cannot bind '{field.StableId}' ({field.Measurement.Unit}) to '{outputField.StableId ?? outputField.Name}' ({outputField.Measurement.Unit}): {exception.Message}");
        }
    }

    internal static DataPreviewSelectionException Failure(DataAsset output, FieldLineage transform, string message) =>
        new(DataPreviewSelectionFailure.Binding, ContractJson.Redact($"Asset '{output.Id}', property '{string.Join('.', transform.TargetPath)}', source '{string.Join(", ", transform.Sources.Select(source => source.Reference))}': {message}"));
}
