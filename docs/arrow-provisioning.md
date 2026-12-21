# Arrow transfers during relational provisioning

Packata provisions each asset from its bound source to the destination. The optional `Packata.Provisioners.Arrow` package adds native Arrow transfer negotiation to `DubUrlProvisioner`. The CLI includes this integration automatically. Libraries that only need row readers or row provisioning can continue using their existing packages and constructors without adding Apache Arrow dependencies.

```csharp
using Packata.Provisioners.Arrow;
using Packata.Provisioners.Database;

var strategy = new ArrowTransferStrategy();
// Configure the connection service and resolve destination/readers after creating the strategy.
var provisioner = new DubUrlProvisioner(destination, readers,
    capabilities: null, transferStrategy: strategy);
await provisioner.LoadDataAsync(contract, cancellationToken);
```

When loading installed connector packs, create the strategy before constructing the connection service, so DubUrl can share the ADBC and Arrow contract types with the connector load context. The strategy uses the selected connector and endpoint capabilities before opening the source. It recognizes native ADBC query sources through the actual resolved `AdbcProviderFactory`, and custom endpoint reader factories can expose an `ArrowEndpointRead` through `IDataEndpointReadCapabilities`. Supply `SupportsRows: false` for an Arrow-only source. An explicitly configured binding, scoped or indexed read, category decoding, or other transformation that requires ordinary reader semantics keeps the row path.

| Source | Destination | Selected transfer |
| --- | --- | --- |
| Native ADBC Arrow query or explicit Arrow stream | Connector registering `ArrowBulkCopyCapability` | Native Arrow batches |
| Ordinary `IDataReader`, or dual-representation source | Connector registering `IBulkCopyProvider` only | Existing row bulk copy |
| Arrow-only source | Row-only destination | `database-transfer-unsupported` |
| Row-only source | Arrow-only destination | `database-transfer-unsupported` |

Arrow ingestion uses the destination's unqualified table name and optional schema. Additional catalog or database qualifiers require the row path if available. The destination validates source field names, types and target columns using its own schema and connector-specific rules. No whole-table conversion or Arrow-to-reader adapter is provided. An ADBC source can reopen as rows when the destination lacks Arrow support, and selection always happens before reading or writing.

## Connectors and versions

Packata uses DubUrl 0.89.0; the optional bulk-copy contract was introduced in [DubUrl 0.87.0](https://github.com/Seddryck/DubUrl/releases/tag/v0.87.0). The [DuckDB provider implementation](https://github.com/Seddryck/DubUrl.Providers/pull/158) was validated with DuckDB 1.5.6. Enable the provider's `duckdb-adbc` connector (`adbc+duckdb://` URLs) from a compatible connector build containing that implementation. The published connector catalog 0.78.0 predates the implementation; upgrade to a connector distribution containing it when available.

| Connector variant | Native Arrow source | Native Arrow destination | Row bulk copy |
| --- | --- | --- | --- |
| DuckDB ADBC (`duckdb-adbc`) | Yes | Yes, with provider PR #158 or later | No registered row bulk-copy adapter |
| DuckDB.NET native | No | No | Yes, with native bulk-copy adapter |
| DuckDB ODBC | No | No | Depends on registered row adapter |
| Other connectors | Actual resolved ADBC factory or explicit reader capability | Actual registration required | Actual registration required |

The initial DuckDB Arrow ingestion supports boolean, signed and unsigned 8/16/32/64-bit integers, floating-point, UTF-8 string and binary values with matching destination types. Incompatible columns or types fail with the provider's error. Connection URL and authentication setup remain the responsibility of the configured connection service and selected provider.

## Ownership, cancellation and partial loads

The provisioner owns each opened Arrow stream and disposes it when ingestion finishes, fails or is cancelled. A database-derived stream also owns the query and its execution resources. The destination provider owns its connection, its ingestion resources and each record batch it reads. Cancellation is passed to the source query, stream and destination provider; each driver's cancellation remains cooperative.

Any failure after transfer selection is propagated to the caller. Packata never retries through rows after an Arrow transfer attempt, including a partial write. Transaction and partial-load semantics are provider-specific. Earlier assets may already have loaded successfully, so a failed multi-asset run can require explicit recovery before retrying. DuckDB's Arrow ingestion uses transactional staging for each individual load.

## Live integration validation

The database-reader tests include a live DuckDB ADBC source and optional end-to-end tests with the provider assembly containing PR #158. Provide `PACKATA_DUCKDB_ADBC_PROVIDER_ASSEMBLY` as the absolute path to the compatible `DubUrl.Provider.DuckDb.Adbc.dll` (from an installed connector or provider build) to run the real destination success, type-mismatch and column-mismatch cases. The native source test runs without that variable, using the DuckDB.NET test driver.

```powershell
dotnet test src/Packata.ResourceReaders.Testing/Packata.ResourceReaders.Testing.csproj -f net10.0 --filter FullyQualifiedName~DatabaseArrowTransferTests
```

For a subprocess test of the CLI with the installed-provider loader, also set `PACKATA_DUCKDB_ADBC_CONNECTOR_ARCHIVE` to the verified connector archive and `PACKATA_DUCKDB_ADBC_CONNECTOR_CATALOG` to its matching catalog. The test installs into an isolated temporary store and provisions two file-backed DuckDB databases.

```powershell
dotnet test src/Packata.Cli.Testing/Packata.Cli.Testing.csproj -f net10.0 --filter FullyQualifiedName~Provision_automatically_negotiates_Arrow
```
