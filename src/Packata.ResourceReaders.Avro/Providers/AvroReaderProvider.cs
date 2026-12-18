using System.Data;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.ResourceReaders.Avro.Tabular;

namespace Packata.ResourceReaders.Avro.Providers;

internal sealed class AvroReaderProvider : IDataEndpointReaderProvider
{
    public bool CanHandle(DataEndpointReadRequest request, ResolvedDataFormat format) =>
        request.Endpoint.Location is PathLocation && format.Name == "avro";

    public ValueTask<IDataReader> OpenAsync(ReaderOpenContext context, CancellationToken cancellationToken = default)
    {
        if (context.Format.Compression is not null)
            throw new NotSupportedException("External compression is not supported for Avro containers.");
        var paths = ((PathLocation)context.Request.Endpoint.Location).Paths;
        return ValueTask.FromResult<IDataReader>(new AvroDataReader(context.Streams, paths, cancellationToken));
    }
}
