using System.Globalization;
using Apache.Arrow.Types;
using System.Security.Cryptography;
using System.Text.Json;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Packata.Arrow;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.ResourceReaders;
using Packata.ResourceReaders.Ndjson;

namespace Packata.Application;

/// <summary>Reads an explicitly selected HTTP representation of a declared output schema.</summary>
/// <remarks>Injected clients must disable automatic redirects. Authentication can be configured per request.</remarks>
public sealed class HttpApiPreview(HttpClient? client = null,
    Action<HttpRequestMessage>? configureRequest = null, long maximumBytes = 64 * 1024 * 1024)
{
    private static readonly HttpClient DefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false });

    public async Task<DataPreviewSample> ReadAsync(DataEndpointReadRequest request, DataPreviewOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Limit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.IsOrdinaryRead()) throw new HttpApiPreviewException("API preview supports ordinary read requests only.");
        if (request.Schema is not { Fields.Count: > 0 } schema)
            throw new HttpApiPreviewException("API preview requires a declared output schema.");
        if (request.Endpoint.Location is not PathLocation { Paths: [var location] }
            || !Uri.TryCreate(location, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new HttpApiPreviewException("API preview requires one absolute HTTP(S) location without embedded credentials or fragments.");
        var format = request.Endpoint.Format?.MediaType ?? request.Endpoint.Format?.Name;
        var media = format switch
        {
            "ndjson" or "jsonl" or "application/x-ndjson" or "application/ndjson" => "application/x-ndjson",
            "arrow" or "application/vnd.apache.arrow.stream" => "application/vnd.apache.arrow.stream",
            _ => throw new HttpApiPreviewException("Select the API response format ndjson or arrow.")
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        var token = timeout.Token;
        try
        {
            using var response = await SendAsync(uri, media, token).ConfigureAwait(false);
            var actual = response.Content.Headers.ContentType?.MediaType;
            if (actual != media && !(media == "application/x-ndjson" && actual == "application/ndjson"))
                throw new HttpApiPreviewException("The API returned an unexpected Content-Type. Check the selected response format.");
            using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var stream = new BoundedResponse(body, hash, maximumBytes, token);
            DataPreviewSample sample;
            if (media == "application/x-ndjson")
            {
                var factory = ResourceReaderFactory.Create(options => options.AddNdjson(), new ResponseResolver(stream));
                var rawSchema = new DataSchema(schema.Fields.Select(field => new DataField(field.Name, "string", Nullable: true)).ToArray());
                var local = request with
                {
                    Endpoint = request.Endpoint with { Kind = EndpointKind.File, Format = new("ndjson") },
                    Schema = rawSchema
                };
                var raw = await new DataPreviewService(factory).ReadAsync(local, options with { Columns = null }, token).ConfigureAwait(false);
                var expected = ArrowSchemaMapper.Map(schema);
                var names = schema.Fields.Select(field => field.Name).ToArray();
                var ordinals = DataPreviewService.SelectColumns(names, options);
                var columns = ordinals.Select(i => new DataPreviewColumn(names[i], DataPreviewService.DeclaredType(schema, names[i]) ?? "unknown")).ToArray();
                var rows = raw.Rows.Select(row =>
                {
                    var values = row.Select((value, i) => ParseValue(value, schema.Fields[i], expected.GetFieldByIndex(i).DataType)).ToArray();
                    return ordinals.Select(i => values[i]).ToArray();
                }).ToArray();
                sample = new(columns, rows);
            }
            else
            {
                sample = await ReadArrowAsync(stream, schema, options, token).ConfigureAwait(false);
            }

            if (options.StructureOnly || sample.Rows.Count == options.Limit)
                return sample with { IsPartial = true };
            // Arrow's end marker may precede the end of the HTTP body.
            await stream.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
            await VerifyCompletionAsync(response, uri, stream.Bytes, hash, token).ConfigureAwait(false);
            return sample;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new HttpApiPreviewException("The API preview timed out."); }
        catch (Exception exception) when (exception is not (HttpApiPreviewException or OperationCanceledException or DataPreviewSelectionException))
        { throw new HttpApiPreviewException("Unable to read the API response. Check network connectivity, payload shape and declared field types."); }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, string media, CancellationToken token)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, uri);
        message.Headers.Accept.ParseAdd(media);
        configureRequest?.Invoke(message);
        var response = await (client ?? DefaultClient).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode && response.RequestMessage?.RequestUri == uri) return response;
        var status = (int)response.StatusCode;
        response.Dispose();
        throw new HttpApiPreviewException($"API request failed (HTTP {status}). Check authentication, endpoint location and redirect configuration.");
    }

    private async Task VerifyCompletionAsync(HttpResponseMessage response, Uri uri, long bytes,
        IncrementalHash hash, CancellationToken token)
    {
        var hasId = response.Headers.TryGetValues("Packata-Transfer-Id", out var ids);
        var hasCompletion = response.Headers.TryGetValues("Packata-Completion", out var links);
        if (!hasId && !hasCompletion) return;
        if (!hasId || !hasCompletion || ids!.SingleOrDefault() is not { } id
            || !Guid.TryParseExact(id, "N", out _) || links!.SingleOrDefault() != $"/transfers/{id}")
            throw new HttpApiPreviewException("Invalid Packata transfer completion headers.");
        var digest = Convert.ToHexString(hash.GetHashAndReset());
        using var completion = await SendAsync(new Uri(uri, $"/transfers/{id}"), "application/json", token).ConfigureAwait(false);
        using var content = await completion.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(new BoundedResponse(content, null, 64 * 1024, token), cancellationToken: token).ConfigureAwait(false);
        var status = json.RootElement;
        if (status.GetProperty("id").GetString() != id || status.GetProperty("state").GetString() != "complete"
            || status.GetProperty("bytes").GetInt64() != bytes
            || !string.Equals(status.GetProperty("sha256").GetString(), digest, StringComparison.OrdinalIgnoreCase))
            throw new HttpApiPreviewException("Packata transfer completion could not be verified.");
    }

    private static async Task<DataPreviewSample> ReadArrowAsync(Stream stream, DataSchema schema,
        DataPreviewOptions options, CancellationToken token)
    {
        using var reader = new ArrowStreamReader(stream, leaveOpen: true);
        var expected = ArrowSchemaMapper.Map(schema);
        var actual = await reader.GetSchema(token).ConfigureAwait(false);
        if (!actual.FieldsList.Select(FieldSignature).SequenceEqual(expected.FieldsList.Select(FieldSignature)))
            throw new HttpApiPreviewException("Arrow fields do not match the declared output schema.");
        var names = schema.Fields.Select(field => field.Name).ToArray();
        var ordinals = DataPreviewService.SelectColumns(names, options);
        var columns = ordinals.Select(i => new DataPreviewColumn(names[i], DataPreviewService.DeclaredType(schema, names[i]) ?? "unknown")).ToArray();
        var rows = new List<object?[]>();
        while (!options.StructureOnly && rows.Count < options.Limit)
        {
            using var batch = await reader.ReadNextRecordBatchAsync(token).ConfigureAwait(false);
            if (batch is null) break;
            for (var index = 0; index < batch.Length && rows.Count < options.Limit; index++)
            {
                token.ThrowIfCancellationRequested();
                var values = schema.Fields.Select((field, ordinal) =>
                {
                    var value = ArrowValue(batch.Column(ordinal), index);
                    return value is not null || field.Nullable ? value
                        : throw new HttpApiPreviewException($"Null API field '{field.Name}'.");
                }).ToArray();
                rows.Add(ordinals.Select(ordinal => values[ordinal]).ToArray());
            }
        }
        return new(columns, rows);
    }

    private static (string Name, ArrowTypeId Type, string? Parameters) FieldSignature(Field field) =>
        (field.Name, field.DataType.TypeId, field.DataType switch
        {
            TimestampType timestamp => $"{timestamp.Unit}:{timestamp.Timezone}",
            Decimal128Type number => $"{number.Precision}:{number.Scale}",
            _ => null
        });

    private static object? ParseValue(object? value, DataField field, IArrowType type)
    {
        if (value is null)
            return field.Nullable ? null : throw new HttpApiPreviewException($"Missing or null API field '{field.Name}'.");
        if (value is not string text) throw new HttpApiPreviewException($"Invalid API field '{field.Name}'.");
        var culture = CultureInfo.InvariantCulture;
        try
        {
            return type switch
            {
                Int8Type => sbyte.Parse(text, culture),
                Int16Type => short.Parse(text, culture),
                Int32Type => int.Parse(text, culture),
                Int64Type => long.Parse(text, culture),
                UInt8Type => byte.Parse(text, culture),
                UInt16Type => ushort.Parse(text, culture),
                UInt32Type => uint.Parse(text, culture),
                UInt64Type => ulong.Parse(text, culture),
                Decimal128Type number => ParseDecimal(text, number),
                DoubleType => double.Parse(text, culture),
                BooleanType => bool.Parse(text),
                StringType => text,
                BinaryType => Convert.FromBase64String(text),
                Date32Type => DateOnly.ParseExact(text, "yyyy-MM-dd", culture),
                TimestampType { Timezone.Length: 0 } => DateTime.Parse(text, culture, DateTimeStyles.RoundtripKind) is { Kind: DateTimeKind.Unspecified } naive
                    ? naive : throw new FormatException(),
                TimestampType when text.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':') => DateTimeOffset.Parse(text, culture, DateTimeStyles.None),
                _ => throw new FormatException()
            };
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        { throw new HttpApiPreviewException($"API field '{field.Name}' does not match its declared type."); }
    }

    private static decimal ParseDecimal(string text, Decimal128Type type)
    {
        var value = decimal.Parse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        var digits = text.TrimStart('+', '-').Split('.');
        var integerDigits = digits[0].TrimStart('0').Length;
        var fractionDigits = digits.Length == 2 ? digits[1].TrimEnd('0').Length : 0;
        if (integerDigits > type.Precision - type.Scale || fractionDigits > type.Scale || fractionDigits > 28
            || integerDigits + fractionDigits > 29)
            throw new FormatException();
        return value;
    }

    private static object? ArrowValue(IArrowArray array, int index) => array.IsNull(index) ? null : array switch
    {
        Int8Array values => values.GetValue(index),
        Int16Array values => values.GetValue(index),
        Int32Array values => values.GetValue(index),
        Int64Array values => values.GetValue(index),
        UInt8Array values => values.GetValue(index),
        UInt16Array values => values.GetValue(index),
        UInt32Array values => values.GetValue(index),
        UInt64Array values => values.GetValue(index),
        DoubleArray values => values.GetValue(index),
        BooleanArray values => values.GetValue(index),
        StringArray values => values.GetString(index),
        BinaryArray values => values.GetBytes(index).ToArray(),
        Decimal128Array values => values.GetValue(index),
        Date32Array values => DateOnly.FromDateTime(values.GetDateTime(index)!.Value),
        TimestampArray { Data.DataType: TimestampType { Timezone.Length: 0 } } values => values.GetTimestamp(index)!.Value.DateTime,
        TimestampArray values => values.GetTimestamp(index),
        _ => throw new HttpApiPreviewException("Unsupported Arrow field type.")
    };

    private sealed class ResponseResolver(Stream stream) : IEndpointStreamResolver
    {
        public ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default) => ValueTask.FromResult(stream);
    }

    private sealed class BoundedResponse(Stream inner, IncrementalHash? hash, long maximumBytes, CancellationToken token) : Stream
    {
        public long Bytes { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Bytes; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), token).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            var size = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, maximumBytes - Bytes + 1)], token).ConfigureAwait(false);
            Bytes += size;
            if (Bytes > maximumBytes) throw new HttpApiPreviewException("API response exceeded the preview byte limit.");
            hash?.AppendData(buffer.Span[..size]);
            return size;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public sealed class HttpApiPreviewException(string message) : Exception(message);
