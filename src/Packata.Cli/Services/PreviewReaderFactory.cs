using System.Data;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Database;
using Packata.ResourceReaders;
using Packata.ResourceReaders.Database;
using Packata.ResourceReaders.Excel;
using Packata.ResourceReaders.Parquet;
using Packata.ResourceReaders.Parquet.Tabular;

namespace Packata.Cli;

internal sealed class PreviewReaderFactory(Uri baseUri, IDatabaseConnectionService? connections,
    IEndpointStreamResolver streams, bool decodeCategories, long stagingMaximumBytes,
    string? decodeCategoriesLanguage = null, string? decodeCategoriesLabel = null) : IDataEndpointReaderFactory, IDataEndpointReadCapabilities
{
    public ValueTask<IDataReader> OpenAsync(DataEndpoint endpoint, DataSchema? schema = null,
        CancellationToken cancellationToken = default) => OpenAsync(new DataEndpointReadRequest(endpoint, schema), cancellationToken);

    public ValueTask<IDataReader> OpenAsync(DataEndpointReadRequest request, CancellationToken cancellationToken = default)
    {
        return CreateFactory(request).OpenAsync(request, cancellationToken);
    }

    public ValueTask<T?> GetCapabilityAsync<T>(DataEndpointReadRequest request, CancellationToken cancellationToken = default)
        where T : class
        => request.Endpoint.Location is ConnectionLocation
            ? CreateFactory(request).GetCapabilityAsync<T>(request, cancellationToken)
            : ValueTask.FromResult<T?>(null);

    internal bool CanRead(DataEndpointReadRequest request) => CreateFactory(request).CanRead(request);

    private ResourceReaderFactory CreateFactory(DataEndpointReadRequest request)
    {
        var format = new DataFormatResolver().Resolve(request.Endpoint);
        if (format.Name is ("parquet" or "pqt") && request.Endpoint.Location is PathLocation && !ParquetDataReader.IsAvailable)
            throw new ParquetRowReaderUnavailableException();
        var acquisition = new ResourceAcquisition(streams, format, stagingMaximumBytes);
        var factory = ResourceReaderFactory.Create(options =>
        {
            if (baseUri.IsFile && streams is PreviewService.RelativeStreamResolver)
                options.LocalGlobBaseDirectory = baseUri.LocalPath;
            options.DecodeCategories = decodeCategories;
            options.DecodeCategoriesLanguage = decodeCategoriesLanguage;
            options.DecodeCategoriesLabel = decodeCategoriesLabel;
            options.CategoryDecodingDiagnostic = message => CommandOutput.Diagnostic(
                new MappingDiagnostic("CLI034", MappingSeverity.Warning, "$.categoryFieldMap", message));
            options.AddExcel().AddParquet();
            if (connections is null) options.AddDatabase(baseUri.IsFile ? baseUri.LocalPath : string.Empty);
            else options.AddDatabase(connections);
        }, acquisition);
        return factory;
    }
}
