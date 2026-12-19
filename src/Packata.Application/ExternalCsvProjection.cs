using Packata.Application.Resolution;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using OdcsContract = Packata.OpenDataContract.DataContract;

namespace Packata.Application;

internal static class ExternalCsvProjection
{
    internal static async Task<(DataEndpointReadRequest Request, Uri BaseUri)?> SelectAsync(
        ContractDocument document, DataAsset output, int? bindingIndex, CancellationToken cancellationToken)
    {
        var transforms = output.Lineage.Where(lineage => lineage.IsComputed).ToArray();
        if (!transforms.SelectMany(transform => transform.Sources).Any(source => source.AssetId is null && source.Reference.IndexOf('#') > 0))
            return null;

        var references = transforms.Select(transform => ResolveReference(document.BaseUri, output, transform)).ToArray();
        var target = references[0];
        RequireSharedSource(output, references, target);

        var baseUri = new Uri(new Uri(target.Path), ".");
        var source = await LoadSourceAsync(document, output, target.Transform, target.Path, baseUri, cancellationToken).ConfigureAwait(false);
        var descriptor = (OdcsContract)source.NativeDocument;
        CheckVersions(output, references, descriptor.Version);

        return (BindSource(source, descriptor, output, references, bindingIndex), baseUri);
    }

    private static void RequireSharedSource(DataAsset output, SourceReference[] references, SourceReference first)
    {
        foreach (var reference in references.Skip(1))
        {
            if (!LocalDefinitionSources.PathComparer.Equals(reference.Path, first.Path) || reference.Id != first.Id)
                throw Failure(output, reference.Transform, "All computed properties must reference the same physical source asset.");
        }
    }

    private static void CheckVersions(DataAsset output, SourceReference[] references, string? actual)
    {
        foreach (var reference in references)
        {
            if (!DefinitionTargets.MatchesVersion(actual, reference.Version))
                throw Failure(output, reference.Transform, "The referenced contract does not match the asserted version.");
        }
    }

    private static DataEndpointReadRequest BindSource(ContractDocument source, OdcsContract descriptor,
        DataAsset output, SourceReference[] references, int? bindingIndex)
    {
        var reference = references[0];
        var transform = reference.Transform;
        if (descriptor.Schema.Where(schema => schema.Id == reference.Id).Take(2).ToArray() is not [var schema])
            throw Failure(output, transform, "The stable schema ID must identify exactly one object in the referenced contract.");

        var mapping = source.Map();
        if (!mapping.IsSuccessful)
            throw Failure(output, transform, "The referenced ODCS contract could not be mapped. " + string.Join(" ", mapping.Diagnostics.Where(item => item.Severity == MappingSeverity.Error).Select(item => item.Message)));
        var contract = mapping.RequireValue();
        if (contract.Assets.Where(asset => asset.Id == schema.Name).Take(2).ToArray() is not [{ Schema: { } sourceSchema } input]
            || input.Lineage.Any(lineage => lineage.IsComputed))
            throw Failure(output, transform, "The stable schema ID must identify a physical source asset with a schema.");

        try
        {
            var request = DataPreviewService.SelectBinding(contract, input, bindingIndex);
            if (references.Any(item => item.FieldId is not null)) request = UnitConversionBinding.RequireDelimitedBinding(output, transform, request);
            return request with
            {
                Schema = output.Schema,
                DerivedCsv = new(output with { Lineage = references.Select(item => item.FieldId is { } id
                    ? UnitConversionBinding.ResolveField(output, item.Transform, input, id, external: true) : item.Transform).ToArray() }, sourceSchema)
                    { ExternalReference = transform.Sources[0].Reference }
            };
        }
        catch (DataPreviewSelectionException exception)
        {
            throw Failure(output, transform, exception.Message);
        }
    }

    private static SourceReference ResolveReference(Uri? baseUri, DataAsset output, FieldLineage transform)
    {
        var source = RequireExternalReference(baseUri, output, transform);
        var (locator, path) = ParseLocalReference(baseUri!, output, transform, source.Reference);
        return BindReferenceLocator(output, transform, locator, path);
    }

    private static LineageSource RequireExternalReference(Uri? baseUri, DataAsset output, FieldLineage transform)
    {
        if (transform.UnitConversion is not null || FieldLineage.IsUnitConversionLogic(transform.Logic))
            _ = UnitConversionBinding.RequireReference(output, transform);
        if (baseUri is not { IsFile: true, IsUnc: false } || transform.Sources is not [{ AssetId: null } source])
            throw Failure(output, transform, "Supply one relative local ODCS contract reference per computed property.");
        return source;
    }

    private static SourceReference BindReferenceLocator(DataAsset output, FieldLineage transform, DefinitionLocator locator, string path)
    {
        if (transform.UnitConversion is not null)
        {
            var (assetId, fieldId) = UnitConversionBinding.PropertyIds(output, transform, locator.Segments);
            return new(transform, path, assetId, locator.Version, fieldId);
        }
        if (locator.Segments is not ["schema", var id])
            throw Failure(output, transform, "Use a contract file followed by '#/schema/<stable-id>'.");
        return new(transform, path, id, locator.Version);
    }

    private static (DefinitionLocator Locator, string Path) ParseLocalReference(Uri baseUri, DataAsset output, FieldLineage transform, string reference)
    {
        DefinitionLocator locator;
        string path;
        try
        {
            locator = DefinitionLocator.Parse(reference);
            if (locator.File.Length == 0) throw new DefinitionResolutionException("RES_LOCATOR", "Supply an external contract file.");
            path = DocumentReferenceResolver.ResolveRelativeFile(locator.File, baseUri.LocalPath);
        }
        catch (DefinitionResolutionException exception)
        {
            throw Failure(output, transform, exception.Message);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            throw Failure(output, transform, "The relative contract path is invalid.");
        }

        return (locator, path);
    }

    private static async Task<ContractDocument> LoadSourceAsync(ContractDocument document, DataAsset output,
        FieldLineage transform, string path, Uri baseUri, CancellationToken cancellationToken)
    {
        try
        {
            var retrieved = await new LocalDefinitionSources(cancellationToken).ReadAsync(path).ConfigureAwait(false);
            var text = retrieved.Syntax.Text;
            var source = ContractDocument.Parse(text, baseUri: baseUri) with { MappingOptions = document.MappingOptions };
            if (source.NativeDocument is OdcsContract { Kind: "DataContract" }) return source;
        }
        catch (DefinitionResolutionException exception)
        {
            throw Failure(output, transform, $"Could not read the referenced ODCS contract. {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or YamlDotNet.Core.YamlException
            or System.Text.Json.JsonException or Newtonsoft.Json.JsonException or NotSupportedException)
        {
            throw Failure(output, transform, "Could not read the referenced ODCS contract.");
        }
        throw Failure(output, transform, "The referenced file must be an ODCS contract.");
    }

    private sealed record SourceReference(FieldLineage Transform, string Path, string Id, string? Version, string? FieldId = null);

    private static DataPreviewSelectionException Failure(DataAsset output, FieldLineage transform, string message)
    {
        var references = string.Join(", ", transform.Sources.Select(source => $"'{source.Reference}'"));
        return new(DataPreviewSelectionFailure.Binding,
            ContractJson.Redact($"Asset '{output.Id}', property '{string.Join(".", transform.TargetPath)}', source {references}: {message}"));
    }
}
