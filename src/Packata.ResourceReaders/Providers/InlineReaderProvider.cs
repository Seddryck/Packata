using System.Data;
using Packata.Core;
using Packata.Core.Contracts;
using Packata.Core.Reading;

namespace Packata.ResourceReaders.Providers;

internal sealed class InlineReaderProvider : IDataEndpointReaderProvider, IReaderBindingProvider
{
    public string BindingKey => InlineFieldBinding.ReaderKey;

    public Type? GetDefaultRepresentation(DataField field)
        => InlineFieldBinding.IsGeoPoint(field) ? typeof(GeoPoint) : null;

    public string? GetUnconvertedText(IDataRecord row, int ordinal) => row.GetValue(ordinal) as string;

    public ReaderFieldBinding? TryBind(ReaderRepresentationRequest request)
        => InlineFieldBinding.IsGeoPoint(request.Field) && RepresentationType.Same(request.RuntimeType, typeof(GeoPoint))
            ? new(request.RuntimeType, InlineFieldBinding.GeoPoint(request.Field, point => point))
            : null;

    public bool CanHandle(DataEndpointReadRequest request, ResolvedDataFormat format) =>
        request.Endpoint.Location is InlineLocation;

    public ValueTask<IDataReader> OpenAsync(ReaderOpenContext context,
        CancellationToken cancellationToken = default)
    {
        var endpoint = context.Endpoint;
        var location = (InlineLocation)endpoint.Location;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (location.UnmaterializedJson is { } json)
                return ValueTask.FromResult<IDataReader>(new Tabular.InlineJsonDataReader(json, context.Schema, endpoint.Id, context.FieldBindings));

            var table = Tabular.InlineDataReader.CreateTable(location.Value, context.Schema, context.FieldBindings);
            return ValueTask.FromResult<IDataReader>(new OwnedDataReader(table.CreateDataReader(), table));
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"Inline endpoint '{endpoint.Id}' is invalid: {exception.Message}",
                nameof(endpoint), exception);
        }
    }
}
