using System.Data;
using System.Text.RegularExpressions;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using PocketCsvReader;
using PocketCsvReader.Avro;

namespace Packata.ResourceReaders.Avro.Providers;

internal sealed class AvroReaderProvider : IDataEndpointReaderProvider
{
    public bool CanHandle(DataEndpointReadRequest request, ResolvedDataFormat format) =>
        request.Endpoint.Location is PathLocation && format.Name == "avro";

    public async ValueTask<IDataReader> OpenAsync(ReaderOpenContext context, CancellationToken cancellationToken = default)
    {
        if (context.Format.Compression is not null)
            throw new NotSupportedException("External compression is not supported for Avro containers.");

        var paths = ((PathLocation)context.Endpoint.Location).Paths;
        var avro = new AvroReader
        {
            UseClrLogicalTypes = true,
            StrictContainerCompatibility = true,
            ValidateAllContainerHeaders = true
        };
        AvroDataReader? reader = null;
        try
        {
            reader = await avro.ToDataReaderAsync(ReaderSource.From(context.Streams, leaveOpen: true),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (reader.WriterSchema.Codec is not ("null" or "deflate" or "snappy" or "zstandard" or "bzip2" or "xz"))
                throw new NotSupportedException($"Unsupported Avro codec '{reader.WriterSchema.Codec}'.");
            reader.WriterSchema.ValidateScalarSchema();
            ValidateLogicalAnnotations(reader.WriterSchema);
            return new OwnedDataReader(reader) { ReadFailure = error => WithSourcePath(error, paths) };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (reader is not null) ResourceDisposal.Run([reader.Dispose], suppressFailures: true);
            throw WithSourcePath(error, paths);
        }
    }

    private static void ValidateLogicalAnnotations(AvroWriterSchema schema)
    {
        foreach (var field in schema.Fields)
        {
            if (field.LogicalType is not { } logical) continue;
            var supported = logical switch
            {
                "date" or "time-millis" => field.PhysicalType == "int",
                "time-micros" or "timestamp-millis" or "timestamp-micros"
                    or "local-timestamp-millis" or "local-timestamp-micros" => field.PhysicalType == "long",
                "uuid" => field.PhysicalType == "string" || field.FixedSize == 16,
                "decimal" => field.PhysicalType is "bytes" or "fixed",
                _ => false
            };
            if (!supported)
                throw new NotSupportedException($"Avro field '{field.Name}' has an invalid or unsupported logical type '{logical}'.");
        }
    }

    private static Exception WithSourcePath(Exception error, IReadOnlyList<string> paths)
    {
        var source = Regex.Match(error.Message, @"^Avro source ([0-9]{1,10}) ",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var index = source.Success && int.TryParse(source.Groups[1].Value, out var ordinal) ? ordinal - 1 : 0;
        var path = index >= 0 && index < paths.Count ? paths[index] : paths[0];
        var message = $"Avro file '{path}': {error.Message}";
        if (error is PlatformNotSupportedException || error.InnerException is PlatformNotSupportedException)
            return new PlatformNotSupportedException(message, error);
        return error is NotSupportedException
            ? new NotSupportedException(message, error)
            : new InvalidDataException(message, error);
    }
}
