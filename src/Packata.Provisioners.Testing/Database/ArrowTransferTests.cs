using System.Data;
using System.Data.Common;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using DubUrl;
using DubUrl.Adbc;
using DubUrl.BulkCopy;
using DubUrl.Mapping;
using DubUrl.Querying.Dialects;
using DubUrl.Querying.Parametrizing;
using Moq;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Provisioners.Arrow;
using Packata.Provisioners.Database;

namespace Packata.Provisioners.Testing.Database;

public sealed class ArrowTransferTests
{
    private static readonly Apache.Arrow.Schema Schema = new Apache.Arrow.Schema.Builder()
        .Field(field => field.Name("id").DataType(Int64Type.Default).Nullable(false))
        .Field(field => field.Name("label").DataType(StringType.Default).Nullable(true)).Build();

    [Test]
    public void Row_provisioning_assemblies_do_not_reference_Arrow()
    {
        var assemblies = new[] { typeof(IDataEndpointReaderFactory).Assembly, typeof(DubUrlProvisioner).Assembly,
            typeof(Packata.Database.DubUrlConnectionService).Assembly };
        foreach (var assembly in assemblies)
        {
            Assert.That(assembly.GetReferencedAssemblies().Select(reference => reference.Name),
                Has.None.StartsWith("Apache.Arrow").And.None.EqualTo("DubUrl.Adbc"));
        }
    }
    [TestCase(true)]
    [TestCase(false)]
    public async Task Prefers_native_batches_even_when_rows_are_available(bool supportsRows)
    {
        var stream = new BatchStream();
        var provider = new RecordingProvider();
        var readers = new Readers(_ => new(_ => ValueTask.FromResult<IArrowArrayStream>(stream), supportsRows));
        var fixture = CreateTarget(provider, rows: supportsRows);
        var provisioner = new DubUrlProvisioner(fixture.Url, readers, capabilities: null, transferStrategy: new ArrowTransferStrategy());

        Assert.That(provisioner.GetOperationSupport().BulkLoading, Is.True);
        Assert.That(await provisioner.LoadDataAsync(Contract("first")), Is.Empty);

        Assert.Multiple(() =>
        {
            Assert.That(provider.Batches, Is.EqualTo(2));
            Assert.That(provider.Values, Is.EqualTo(new long?[] { 1, 2, 3, 4 }));
            Assert.That(provider.Labels, Is.EqualTo(new string?[] { null, "one", null, "two" }));
            Assert.That(provider.Stream, Is.SameAs(stream));
            Assert.That(stream.Disposals, Is.EqualTo(1));
            Assert.That(readers.RowOpens, Is.Zero);
        });
        fixture.RowEngine.Verify(x => x.Write(It.IsAny<string>(), It.IsAny<IDataReader>()), Times.Never);
    }

    [Test]
    public async Task Selects_the_path_per_asset_and_falls_back_before_opening_a_stream()
    {
        var stream = new BatchStream();
        var arrowOpens = 0;
        var readers = new Readers(request => request.AssetPath == "first"
            ? new(_ => { arrowOpens++; return ValueTask.FromResult<IArrowArrayStream>(stream); }) : null);
        var provider = new RecordingProvider();
        var fixture = CreateTarget(provider, rows: true);
        var provisioner = new DubUrlProvisioner(fixture.Url, readers, capabilities: null, transferStrategy: new ArrowTransferStrategy());

        Assert.That(await provisioner.LoadDataAsync(Contract("first", "second")), Is.Empty);
        Assert.That(arrowOpens, Is.EqualTo(1));
        Assert.That(readers.RowOpens, Is.EqualTo(1));
        Assert.That(provider.Batches, Is.EqualTo(2));
        fixture.RowEngine.Verify(x => x.Write(It.Is<string>(name => name.Contains("second")), readers.Reader.Object), Times.Once);
        fixture.RowEngine.Verify(x => x.Dispose(), Times.Once);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Row_only_destination_never_opens_arrow_stream(bool rowsAvailable)
    {
        var readers = new Readers(_ => new(_ => throw new AssertionException("Arrow stream opened"), rowsAvailable));
        var fixture = CreateTarget(null, rows: true);
        var provisioner = new DubUrlProvisioner(fixture.Url, readers, capabilities: null, transferStrategy: new ArrowTransferStrategy());

        if (rowsAvailable)
        {
            Assert.That(await provisioner.LoadDataAsync(Contract("first")), Is.Empty);
        }
        else
        {
            Assert.That(async () => await provisioner.LoadDataAsync(Contract("first")),
                Throws.TypeOf<DatabaseTransferNotSupportedException>().With.Message.Contains("first"));
        }
        Assert.That(readers.RowOpens, Is.EqualTo(rowsAvailable ? 1 : 0));
    }

    [Test]
    public void Arrow_only_destination_rejects_row_only_source_before_opening_it()
    {
        var readers = new Readers(_ => null);
        var fixture = CreateTarget(new RecordingProvider(), rows: false);
        var provisioner = new DubUrlProvisioner(fixture.Url, readers, capabilities: null, transferStrategy: new ArrowTransferStrategy());

        Assert.That(async () => await provisioner.LoadDataAsync(Contract("first")),
            Throws.TypeOf<DatabaseTransferNotSupportedException>().With.Message.Contains("first"));
        Assert.That(readers.RowOpens, Is.Zero);
    }

    [TestCase("schema")]
    [TestCase("type")]
    [TestCase("partial")]
    [TestCase("source")]
    [TestCase("cancel")]
    public void Transfer_failure_disposes_stream_and_does_not_retry_rows(string failure)
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new BatchStream(failure == "source");
        var provider = new RecordingProvider(failure, cancellation);
        var readers = new Readers(_ => new(_ => ValueTask.FromResult<IArrowArrayStream>(stream)));
        var fixture = CreateTarget(provider, rows: true);
        var provisioner = new DubUrlProvisioner(fixture.Url, readers, capabilities: null, transferStrategy: new ArrowTransferStrategy());

        if (failure == "cancel")
        {
            Assert.That(async () => await provisioner.LoadDataAsync(Contract("first"), cancellation.Token),
                Throws.InstanceOf<OperationCanceledException>());
        }
        else if (failure is "schema" or "type")
        {
            Assert.That(async () => await provisioner.LoadDataAsync(Contract("first")),
                Throws.TypeOf<NotSupportedException>());
        }
        else
        {
            Assert.That(async () => await provisioner.LoadDataAsync(Contract("first")), Throws.InvalidOperationException);
        }
        Assert.Multiple(() =>
        {
            Assert.That(readers.RowOpens, Is.Zero);
            Assert.That(stream.Disposals, Is.EqualTo(1));
            Assert.That(provider.Batches, Is.EqualTo(failure is "schema" or "type" ? 0 : 1));
        });
        fixture.RowEngine.Verify(x => x.Write(It.IsAny<string>(), It.IsAny<IDataReader>()), Times.Never);
    }

    private static DataContract Contract(params string[] assets)
    {
        var endpoint = new DataEndpoint("source", null, EndpointKind.Database, null, new ConnectionLocation("test", "host"));
        var schema = new DataSchema([new DataField("id", "integer"), new DataField("label", "string")]);
        return new(new("contract"), new(), assets.Select(name => new DataAsset(name, name, name, null, AssetKind.Table,
            schema, [new EndpointBinding(endpoint.Id, name)])).ToArray(), [endpoint], new());
    }

    private static (ConnectionUrl Url, Mock<IBulkCopyEngine> RowEngine) CreateTarget(IArrowBulkCopyProvider? arrow, bool rows)
    {
        var rowEngine = new Mock<IBulkCopyEngine>();
        var rowProvider = new Mock<IBulkCopyProvider>();
        rowProvider.Setup(x => x.Create(It.IsAny<ConnectionUrl>(), It.IsAny<IBulkCopyDependencyResolver>())).Returns(rowEngine.Object);
        var factory = new Mock<DbProviderFactory>();
        factory.Setup(x => x.CreateConnectionStringBuilder()).Returns(new DbConnectionStringBuilder());
        var dialects = new DialectRegistryBuilder();
        dialects.AddDialect<DubUrl.Provider.DuckDb.Sql.DuckDbDialect>(["duckdb"]);
        var dialect = dialects.Build().Get<DubUrl.Provider.DuckDb.Sql.DuckDbDialect>();
        var registration = new ProviderRegistration("Test", ["test"], "Test", () => factory.Object,
            dialect, Mock.Of<IParametrizer>, _ => Mock.Of<IMapper>()) { BulkCopyProvider = rows ? rowProvider.Object : null };
        if (arrow is not null) registration.WithCapabilities(new ArrowBulkCopyCapability(arrow));
        var catalog = new ProviderCatalogBuilder();
        catalog.AddProvider(registration);
        var connection = new Mock<ConnectionUrl>("test://host", catalog.Build());
        connection.Setup(x => x.Dialect).Returns(dialect);
        connection.Setup(x => x.BulkCopyProvider).Returns(rows ? rowProvider.Object : null);
        return (connection.Object, rowEngine);
    }

    private sealed class Readers(Func<DataEndpointReadRequest, ArrowEndpointRead?> capability)
        : IDataEndpointReaderFactory, IDataEndpointReadCapabilities
    {
        public int RowOpens { get; private set; }
        public Mock<IDataReader> Reader { get; } = new();
        public ValueTask<T?> GetCapabilityAsync<T>(DataEndpointReadRequest request, CancellationToken cancellationToken = default)
            where T : class
            => ValueTask.FromResult(typeof(T) == typeof(ArrowEndpointRead) ? capability(request) as T : null);
        public ValueTask<IDataReader> OpenAsync(DataEndpointReadRequest request, CancellationToken cancellationToken = default)
            => OpenAsync(request.Endpoint, request.Schema, cancellationToken);
        public ValueTask<IDataReader> OpenAsync(DataEndpoint endpoint, DataSchema? schema = null, CancellationToken cancellationToken = default)
        {
            RowOpens++;
            return ValueTask.FromResult(Reader.Object);
        }
    }

    private sealed class BatchStream(bool sourceFailure = false) : IArrowArrayStream
    {
        private int _next;
        public Apache.Arrow.Schema Schema => ArrowTransferTests.Schema;
        public int Disposals { get; private set; }
        public ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = _next++;
            if (sourceFailure && batch == 1) throw new InvalidOperationException("source error");
            if (batch >= 2) return ValueTask.FromResult<RecordBatch?>(null);
            var ids = new Int64Array.Builder().Append((2 * batch) + 1).Append((2 * batch) + 2).Build();
            var labels = new StringArray.Builder().AppendNull().Append(batch == 0 ? "one" : "two").Build();
            return ValueTask.FromResult<RecordBatch?>(new RecordBatch(Schema, [ids, labels], 2));
        }
        public void Dispose() => Disposals++;
    }

    private sealed class RecordingProvider(string? failure = null, CancellationTokenSource? cancellation = null) : IArrowBulkCopyProvider
    {
        public int Batches { get; private set; }
        public List<long?> Values { get; } = [];
        public List<string?> Labels { get; } = [];
        public IArrowArrayStream? Stream { get; private set; }
        public async Task WriteAsync(ConnectionUrl connectionUrl, string tableName, string? schemaName,
            IArrowArrayStream source, IReadOnlyDictionary<string, string>? columnMapping, CancellationToken cancellationToken)
        {
            Stream = source;
            if (failure is "schema" or "type") throw new NotSupportedException("Incompatible destination schema");
            while (await source.ReadNextRecordBatchAsync(cancellationToken) is { } batch)
            {
                using (batch)
                {
                    Batches++;
                    for (var index = 0; index < batch.Length; index++)
                    {
                        Values.Add(((Int64Array)batch.Column(0)).GetValue(index));
                        Labels.Add(((StringArray)batch.Column(1)).GetString(index));
                    }
                    if (failure == "partial") throw new InvalidOperationException("partial write");
                    if (failure == "cancel") cancellation!.Cancel();
                }
            }
        }
    }
}
