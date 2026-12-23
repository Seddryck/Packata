---
title: Schema inference
parent: Command-line interface
grand_parent: Reference
nav_order: 1
nav_exclude: false
permalink: /cli-inference/
---

<!-- cli:schema infer -->
<!-- cli:infer -->
## schema infer / infer

```text
packata schema infer [SOURCE] [OPTIONS]
packata infer [SOURCE] [OPTIONS]
packata schema infer <SOURCE> --asset <ID> [OPTIONS]
packata infer <SOURCE> --asset <ID> [OPTIONS]
packata schema infer <SOURCE> --input-format json-schema [--asset <ID>] [--output <PATH> --output-format <FORMAT>]
packata schema infer --file <PATH_OR_URL> [--file-format <FORMAT>] [OPTIONS]
packata schema infer --table <NAME> --connection-env <VARIABLE> [--catalog <NAME>] [--schema <NAME>] [OPTIONS]
```

The `infer` entry point is an alias for schema inference, with the same options and behavior.
Supply an ODCS YAML or Data Package v2 JSON/YAML descriptor. Packata detects its standard
from the contents unless you set `--input-format`, and accepts extensionless descriptors.
Descriptors can be local or served over HTTP/HTTPS, directly or inside ZIP, TAR,
TAR.GZ or TAR.BR archives. Archives use the [shared descriptor-selection rules]({{ '/cli/' | relative_url }}).

Select one exact asset with exactly one endpoint binding. For CSV inference, that binding
must provide a single CSV, TSV or PSV path.
For a database, the shared service discovers the selected physical object's metadata and
reports diagnostics when discovery is partial.

Excel (`xls`/`xlsx`) and Parquet (`parquet`/`pqt`) bindings also use one file path.
Parquet extracts declared footer metadata without sampling rows; Excel profiles one
rectangular worksheet and reports sampling uncertainty. Both standards support local,
HTTP/HTTPS and archive-relative files. Relative paths resolve against the descriptor's
local directory, remote URL directory, or archive member directory. Absolute HTTP/HTTPS
data URLs are independent of that base. Archive traversal outside the root is rejected.
Explicit format takes precedence over a recognized media type and path extension,
including URLs with query parameters or no extension. Unsupported formats remain unsupported.

Excel and Parquet require seekable streams. The CLI stages non-seekable HTTP/ZIP
inputs into temporary files, deleted on success, failure or cancellation. Staging is
limited to 256 MiB by default, configurable per invocation with `--staging-maximum-bytes`.
Excel additionally enforces its workbook limit (64 MiB by default, or `--maximum-bytes`);
the smaller limit applies while staging, with a distinct workbook-limit diagnostic.
Limits are checked while copying, even without a trustworthy Content-Length.
HTTP descriptor/archive transfers and non-seekable CSV reads retain a separate fixed
256 MiB limit. TAR materialization retains its separate [storage limits]({{ '/guides/readers-storage/' | relative_url }}#read-a-tar-package-in-net).
Parquet still reads only footer metadata after staging; staging may transfer the entire
file, without materializing rows. Existing footer/field/depth and sampling limits apply.
Seekable inputs pass through without staging or a complete-file staging cap. See the
[shared staging policy]({{ '/guides/readers-storage/' | relative_url }}#stage-excel-and-parquet-resources)
for stream ownership, temporary disk requirements and cancellation limitations.

HTTP uses the existing GET transport and .NET redirect behavior. Public and pre-signed
HTTPS object URLs work without native cloud-provider configuration. No CLI HTTP header,
interactive login or credential configuration is added; do not put credentials in
descriptors. HTTP errors fail inference without writing output. Displayed URLs redact
queries, fragments and user information. Native `s3://` and Azure schemes are unsupported.

| Option | Values / default | Meaning |
| --- | --- | --- |
| `--input-format <FORMAT>` | `auto`, `odcs`, `datapackage`, `json-schema`, `linkml` | Defaults to `auto` for descriptor detection. Select `json-schema` or `linkml` explicitly for schema inference. |
| `--class <NAME>` | Optional | Select the concrete LinkML class; required when the choice is ambiguous. |
| `--allow-loss` | Off | Allow diagnosed LinkML projection and target-representation losses. |
| `--asset <ID>` | Required for descriptor input | Exact canonical asset identifier. With direct or JSON Schema input, sets the new asset and contract ID and defaults to `dataset`. |
| `--output <PATH>`, `-o <PATH>` | Omitted | Write a descriptor to a **new** file. Missing parent directories are created. |
| `--output-format <FORMAT>` | `odcs` or `datapackage` | Required with `--output` in direct and JSON Schema modes. |
| `--write` | Off | Atomically replace an ordinary local descriptor; rejected for remote/archive sources; mutually exclusive with `--output` |
| `--maximum-records <COUNT>` | Positive integer; `1000` | Maximum sampled CSV/Excel data records; ignored for databases, rejected for Parquet |
| `--maximum-bytes <COUNT>` | Positive integer; CSV unlimited, Excel 64 MiB when omitted | CSV sample byte limit or complete Excel workbook byte limit; ignored for databases, rejected for Parquet |
| `--staging-maximum-bytes <COUNT>` | Positive integer; `268435456` (256 MiB) | Per-resource copy limit for non-seekable Excel/Parquet input; independent of footer/sample limits; ignored for CSV/database inference |
| `--culture <NAME>` | Invariant culture when omitted/empty | Culture for inferred CSV values, e.g. `fr-FR`; ignored for databases |
| `--header <MODE>` | `auto`, `present`, `absent`; `auto` | CSV/Excel header mode; auto honors a declared header hint; ignored for databases, rejected for Parquet |
| `--sheet-name <NAME>` | Omitted | Excel worksheet name, overriding endpoint selection; mutually exclusive with sheet number |
| `--sheet-number <NUMBER>` | Positive integer; endpoint hint or first worksheet | Excel worksheet number starting at one; mutually exclusive with sheet name |
| `--no-dialect-inference` | Off | Use contract dialect hints without inferring a CSV dialect; ignored for databases |
| `--connector <SCHEME=ID>` | Repeatable; persisted preferences otherwise | Invocation-only connector preference |
| `--connection-env <ENDPOINT=VARIABLE>` | Repeatable; no override by default | Runtime database URL from a named environment variable; not persisted |
| `--access-token-file-env <ENDPOINT=VARIABLE>` | Repeatable; no override by default | SQL Server Entra credential file path from a named environment variable |

CSV sampling and dialect options do not affect database discovery, but their supplied values
still have to pass syntax and value validation.
Explicit culture/dialect switches are rejected for Excel. Explicit CSV sampling,
header, culture and dialect switches are rejected for Parquet. Excel sheet switches
are rejected for other file formats. Omitting these options permits normal dispatch.

An enriched descriptor keeps the source representation. Use `--output` or its alias, `-o`, to create a new file.
See [database override precedence]({{ '/cli-database/' | relative_url }}#invocation-overrides)
for runtime connection settings.

```console
packata schema infer datapackage.json --asset customers --header present --maximum-records 100
packata infer datapackage.json --asset customers --maximum-bytes 1048576 --culture en-US
packata schema infer datapackage.json --asset customers --no-dialect-inference --output enriched.json
packata schema infer contract.yaml --asset customers --connector postgresql=postgresql-npgsql --connection-env warehouse=WAREHOUSE_URL
packata schema infer workbook-contract.yaml --asset measurements --sheet-name Measurements --header present --write
packata schema infer parquet-contract.yaml --asset measurements --output enriched.yaml
packata schema infer https://example.org/contracts/contract.yaml --asset customers
packata schema infer https://example.org/packages/package.tar.gz --asset customers
```

## Infer fields directly from files and databases

Choose `--file` for one CSV, TSV, PSV, Excel, or Parquet file. The CLI accepts local paths, file
URIs, and HTTP(S) URLs. It recognizes the format from the extension. Use `--file-format` when
the extension is missing or misleading. The sampling, header, worksheet, and staging options
above apply to the same formats as they do with a descriptor.

```console
packata schema infer --file customers.csv --header present
packata schema infer --file workbook.xlsx --sheet-name Measurements
packata schema infer --file https://example.org/download --file-format parquet
packata schema infer --file customers.csv --asset customers --output datapackage.json --output-format datapackage
```

Choose `--table` for a database table or view. With this mode, pass only the environment
variable name to `--connection-env`. Set the variable to a DubUrl connection URL. Use
`--catalog` or `--schema` with an unqualified object name, or supply a qualified name
directly to `--table`. Existing connector preferences and `--connector SCHEME=ID` apply.
For SQL Server token authentication, use `--access-token-file-env source=VARIABLE`.

```console
packata schema infer --table customers --schema sales --connection-env WAREHOUSE_URL
packata schema infer --table sales.customers --connection-env WAREHOUSE_URL --asset customers --output customers.odcs.yaml --output-format odcs
```

Both modes report fields by default. To create a descriptor, supply `--output` and
`--output-format`. Direct inference accepts neither a positional descriptor nor `--write`.
The asset and contract ID default to `dataset`. ODCS output uses version `1.0.0` and status
`draft`. Packata validates the descriptor before creating the file.

Generated file bindings omit user information, URL queries, and fragments. A local Data
Package resource must be in the output directory or one of its subdirectories to keep its path. Otherwise
Packata writes a schema-only Data Package. Database bindings omit URL credentials and provider
options. For subsequent descriptor-based invocations, use `--connection-env source=VARIABLE`
with ODCS or `--connection-env <ASSET>-endpoint=VARIABLE` with a Data Package.

## Infer fields from JSON Schema

Pass a local JSON file or an HTTP(S) URL for a standalone JSON Schema document.
Packata reads the declared fields and prints their types, formats, requiredness,
and nullability without reading sample records. Use the `infer` alias for the
same operation.

```console
packata schema infer orders.schema.json --input-format json-schema
packata schema infer orders.schema.json --input-format json-schema --asset orders --output contract.odcs.yaml --output-format odcs
packata schema infer orders.schema.json --input-format json-schema --asset orders --output datapackage.json --output-format datapackage
```

| Supported declarations | Mapping |
| --- | --- |
| Draft 2020-12 or omitted `$schema` | An object describes a record. A non-nullable array with one non-nullable object item schema describes a collection of those records. |
| `type`, `properties`, `required`, `items` | Each field has an explicit `string`, `boolean`, `integer`, `number`, `object`, or `array` type. A field can union that type with `null`. Properties and homogeneous item schemas are read recursively, and `required` names declared properties. |
| `format`, `description`, dataset `title` | Formats on strings are retained. `date`, `date-time`, and `time` also select the corresponding logical type. |
| Boolean `additionalProperties` | Controls whether the record accepts fields beyond those declared. The JSON Schema default is open. Packata warns when a nested object is closed. |
| Field constraints | `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `multipleOf`, `minLength`, `maxLength`, `pattern`, `enum`, `minItems`, `maxItems`, `uniqueItems`, `minProperties`, and `maxProperties` on applicable field types. |

`required` controls whether a property must appear. A type that includes `null`
allows a null value, subject to the field's other constraints. The report shows these
separately. For example, a required nullable field must be present and may contain null.

JSON Schema composition, references (including local references), tuples, boolean schemas,
and unions with multiple non-null types produce errors with the offending location.
Packata does not resolve or fetch references. Warnings identify dropped information such as
field titles, examples, defaults, root constraints, and the outer array wrapper.

Choose `--output-format odcs` for a schema-only ODCS YAML contract with draft status and
version `1.0.0`. ODCS v3.2 preserves presence but omits value nullability and warns on
constraints it cannot express. Choose `--output-format datapackage` for a Data Package v2
JSON descriptor with an empty inline resource. It stores nested array and object shapes in
field `jsonSchema` constraints. Packata reloads those as constraints, and mixed property
presence requirements may be lost because field matching is set at table level.
Review conversion warnings before using either descriptor. The operation rejects
`--write` and options for database discovery, sampling, or staging.

For schema semantics, see the [JSON Schema Draft 2020-12 validation specification](https://json-schema.org/draft/2020-12/json-schema-validation).

## Output and mutation

Inference prints a human-readable report of its mapping and inference decisions, the selected
schema and dialect, and confidence where available. The report has no machine-readable
output contract.

Without an output option, the descriptor is left unchanged. Choose `--output` to create a
new enriched file; an existing file is refused. Choose `--write` only when you want to replace
the source itself. That update has no overwrite prompt.

`--write` is rejected for remote and archived descriptors before acquisition. `--output`
normalizes all remote-relative resource paths to absolute URLs and reports `CLI131` so
reloading the standalone descriptor retains their original targets. Archived descriptors
can be saved only when all resource references already use absolute locators; archive-relative
references cause an explicit refusal before any output is written. Archives are neither
extracted nor repackaged by inference. Updates retain atomic local-write protections.

An update enriches the selected resource or schema and its endpoint metadata. It does not
convert the document into another standard. Review preservation warnings before accepting it:
JSON or YAML is reserialized, comments and formatting may change, YAML anchors are not
guaranteed to round-trip, and unsupported source constructs can limit the update.

Parquet maps declared scalar types/nullability, structs and lists; unsupported maps or
legacy repeated fields produce error diagnostics. Nested schemas are display-only in
the current document updater and persistence fails before writing. Physical Parquet
facets remain in the library result and generate a warning when only scalar logical
types/nullability are written. No CSV dialect is generated for Parquet.

Excel preserves selected sheet/header/leading-row decisions in spreadsheet dialect
settings or ODCS Packata custom properties. Sampling never establishes requiredness;
new fields are optional and authored requiredness is preserved. Formula caches may be
stale, merged cells are not filled forward, and ambiguous headers/mixed types produce
diagnostics. Named tables, arbitrary ranges and multi-row headers are unsupported.
See [file schema inference]({{ '/file-schema-inference/' | relative_url }}) for library examples, mappings,
stream ownership, resource limits and further limitations.

Runtime connection overrides are not saved in the enriched contract. Relative output paths
resolve from the working directory, while data paths resolve from the contract's resource
context. Temporary staging filenames never replace resource identities.

## Exit codes

| Code | Meaning |
| --- | --- |
| `0` | Inference completed |
| `1` | Inference, input, write or database operation failed |
| `2` | Inference caught cancellation; also CLI invocation/settings errors |
| `130` | Framework-level cancellation when handled before/around command execution |

These are the legacy inference semantics, not the `0/1/2/3/130` contract of validation/inspection/export/preview/diff. CSV inference is synchronous inside its command path and may not stop mid-sample. See [read/infer task guide]({{ '/guides/data/' | relative_url }}).
