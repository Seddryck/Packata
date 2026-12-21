using System.Runtime.InteropServices;
using System.Reflection;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using DubUrl;
using DubUrl.Adbc;
using DubUrl.Mapping;
using DubUrl.Provider.DuckDb.Mapping;
using DubUrl.Provider.DuckDb.Sql;
using DubUrl.Querying.Dialects;
using DubUrl.Querying.Parametrizing;
using DuckDB.NET.Data;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Database;
using Packata.Provisioners.Arrow;
using Packata.Provisioners.Database;
using Packata.ResourceReaders.Database;

namespace Packata.ResourceReaders.Testing;

[NonParallelizable]
public sealed class DatabaseArrowTransferTests
{
    [TestCase("recorded")]
    [TestCase("live")]
    [TestCase("type")]
    [TestCase("column")]
    public async Task Discovers_native_database_query_and_streams_nullable_batches_from_the_bound_table(string mode)
    {
        var assemblyPath = Environment.GetEnvironmentVariable("PACKATA_DUCKDB_ADBC_PROVIDER_ASSEMBLY");
        if (mode != "recorded" && string.IsNullOrWhiteSpace(assemblyPath))
            Assert.Ignore("Set PACKATA_DUCKDB_ADBC_PROVIDER_ASSEMBLY to a compatible DuckDB ADBC provider build with Arrow ingestion.");
        var originalDriverPath = Environment.GetEnvironmentVariable("ADBC_DRIVER_PATH");
        var directory = Path.Combine(TestContext.CurrentContext.WorkDirectory, "arrow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "source.duckdb");
            await using (var seed = new DuckDBConnection($"DataSource={path}"))
            {
                await seed.OpenAsync();
                await using var command = seed.CreateCommand();
                command.CommandText = "CREATE TABLE source_table AS SELECT i::BIGINT AS id, CASE WHEN i % 2 = 0 THEN NULL::VARCHAR ELSE 'value' END AS label FROM range(1100000) AS t(i)";
                await command.ExecuteNonQueryAsync();
            }

            var filename = OperatingSystem.IsWindows() ? "duckdb.dll" : OperatingSystem.IsMacOS() ? "libduckdb.dylib" : "libduckdb.so";
            var library = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", filename);
            var nativeProvider = AdbcProviderFactory.FromNative(library, "duckdb_adbc_init");
            var dialects = new DialectRegistryBuilder();
            dialects.AddDialect<DuckDbDialect>(["duckdb"]);
            var dialect = dialects.Build().Get<DuckDbDialect>();
            var sink = new RecordingProvider();
            IArrowBulkCopyProvider target = sink;
            var destinationPath = Path.Combine(directory, "destination.duckdb");
            if (mode != "recorded")
            {
                // Scope discovery to the native test driver for this test process only.
                Environment.SetEnvironmentVariable("ADBC_DRIVER_PATH", Path.GetDirectoryName(library));
                var assembly = Assembly.LoadFrom(assemblyPath!);
                var providerType = assembly.GetType("DubUrl.Provider.DuckDb.Adbc.DuckDbArrowBulkCopyProvider", throwOnError: true)!;
                target = (IArrowBulkCopyProvider)Activator.CreateInstance(providerType)!;
                await using var destination = new DuckDBConnection($"DataSource={destinationPath}");
                await destination.OpenAsync();
                await using var create = destination.CreateCommand();
                create.CommandText = mode switch
                {
                    "type" => "CREATE TABLE Destination(id VARCHAR, label VARCHAR)",
                    "column" => "CREATE TABLE Destination(id BIGINT, other VARCHAR)",
                    _ => "CREATE TABLE Destination(id BIGINT, label VARCHAR)"
                };
                await create.ExecuteNonQueryAsync();
            }
            var catalog = new ProviderCatalogBuilder().WithRootPath(directory);
            var registration = new ProviderRegistration("DuckDB", ["adbc+duckdb"], "DubUrl.Provider.DuckDb.Adbc",
                () => nativeProvider, dialect, () => new PositionalParametrizer(),
                context => new DuckdbAdbcMapper(context.ConnectionStringBuilder, context.Dialect, context.Parametrizer, context.RootPath));
            registration.WithCapabilities(new ArrowBulkCopyCapability(target));
            catalog.AddProvider(registration);
            using var connections = new DubUrlConnectionService(catalog.Build());
            var readers = ResourceReaderFactory.Create(options => options.AddDatabase(connections));
            var endpoint = new DataEndpoint("source", null, EndpointKind.Database, null,
                new ConnectionLocation("adbc+duckdb", ConnectionUrl: "adbc+duckdb://./source.duckdb"));
            var schema = new DataSchema([new DataField("id", "integer"), new DataField("label", "string", Nullable: true)]);
            var asset = new DataAsset("transfer", "Destination", "Destination", null, AssetKind.Table,
                schema, [new EndpointBinding(endpoint.Id, "source_table")]);
            var contract = new DataContract(new("transfer"), new(), [asset], [endpoint], new());
            var destinationLocation = new ConnectionLocation("adbc+duckdb", ConnectionUrl: "adbc+duckdb://./destination.duckdb");
            var provisioner = new DubUrlProvisioner(connections.Resolve(destinationLocation), readers,
                capabilities: null, transferStrategy: new ArrowTransferStrategy());

            var query = await readers.GetCapabilityAsync<DatabaseQueryEndpoint>(new(endpoint, schema, "source_table"));
            Assert.That(query, Is.Not.Null);
            Assert.That(query!.Connection.ProviderFactory, Is.SameAs(nativeProvider));
            if (mode is "type" or "column")
                Assert.That(async () => await provisioner.LoadDataAsync(contract), Throws.TypeOf<NotSupportedException>());
            else
                Assert.That(await provisioner.LoadDataAsync(contract), Is.Empty);
            if (mode == "recorded")
            {
                Assert.Multiple(() =>
                {
                    Assert.That(sink.Rows, Is.EqualTo(1100000));
                    Assert.That(sink.Nulls, Is.EqualTo(550000));
                    Assert.That(sink.Batches, Is.GreaterThan(1));
                });
            }
            else
            {
                await using var destination = new DuckDBConnection($"DataSource={destinationPath}");
                await destination.OpenAsync();
                await using var count = destination.CreateCommand();
                count.CommandText = "SELECT count(*) FROM Destination";
                Assert.That(await count.ExecuteScalarAsync(), Is.EqualTo(mode == "live" ? 1100000L : 0L));
                if (mode == "live")
                {
                    count.CommandText = "SELECT count(*) FROM Destination WHERE label IS NULL";
                    Assert.That(await count.ExecuteScalarAsync(), Is.EqualTo(550000L));
                }
            }
            File.Delete(path);
            Assert.That(File.Exists(path), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ADBC_DRIVER_PATH", originalDriverPath);
            Directory.Delete(directory, true);
        }
    }

    private sealed class RecordingProvider : IArrowBulkCopyProvider
    {
        public long Rows { get; private set; }
        public long Nulls { get; private set; }
        public int Batches { get; private set; }
        public async Task WriteAsync(ConnectionUrl connectionUrl, string tableName, string? schemaName,
            IArrowArrayStream source, IReadOnlyDictionary<string, string>? columnMapping, CancellationToken cancellationToken)
        {
            Assert.That(tableName, Is.EqualTo("Destination"));
            Assert.That(source.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "id", "label" }));
            while (await source.ReadNextRecordBatchAsync(cancellationToken) is { } batch)
            {
                using (batch)
                {
                    Assert.That(batch.Column(0), Is.TypeOf<Int64Array>());
                    Assert.That(batch.Column(1), Is.TypeOf<StringArray>());
                    Rows += batch.Length;
                    Nulls += batch.Column(1).NullCount;
                    Batches++;
                }
            }
        }
    }
}
