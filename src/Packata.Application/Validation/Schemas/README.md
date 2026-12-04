# Pinned descriptor schemas

Official artifacts are embedded verbatim and verified against their registered SHA-256. Validation never downloads schemas. The dated inventory, including snapshot dates and commit-pinned sources, lives in [odcs-revisions.json](odcs-revisions.json).

`odcs-spatial-rfc0048-options.json` is Packata's proposed spatial profile fragment,
based on [Bitol RFC-0048](https://github.com/bitol-io/tsc/blob/main/rfcs/0048-geometry-geography.md).
It is not an approved ODCS v3.2.0 artifact. `EnableSpatialRfc0048` selects a separate
profile URI and extends the pinned schema in memory. The original artifact and default
profile reject geometry/geography. Spatial option scalar types, subtypes, CRS,
dimensions, encodings, algorithms, bbox lengths, orientation and epoch are checked
only for the corresponding spatial logical types.

| File | Source | SHA-256 |
| --- | --- | --- |
| `odcs-v3.2.0.json` | `bitol-io/open-data-contract-standard`, release commit `f0bdad95346905d500be5ef4b2c2d9b1d95223b7`, `schema/odcs-json-schema-v3.2.0.json` | `edb41f33ec46e84780e99872ab2bd67f074959d2bf3e9c9fc54e61f8982b0d93` |
| `odcs-v3.2.0-20261029.json` | [October 29 official snapshot](https://github.com/bitol-io/open-data-contract-standard/blob/a8632613269c53f5f6b08f37951ee9d8c85ea87b/schema/odcs-json-schema-v3.2.0-20261029.json) | `015669375144f70d5b961dcfa0fdaad4a7f6c07e4cead34bd57402e5d466762d` |
| `datapackage.json` | `https://datapackage.org/profiles/2.0/datapackage.json`, retrieved 2026-10-30 | `a9ef0fc168b3402ae7aa7d22bbcb798e0db6b639e7ee15ff4aa177463cea7112` |

ODCS is Copyright The Linux Foundation and contributors, Apache-2.0
([upstream license](https://github.com/bitol-io/open-data-contract-standard/blob/f0bdad95346905d500be5ef4b2c2d9b1d95223b7/LICENSE)).
Data Package is from Frictionless Data / Open Knowledge Foundation, dedicated to
the public domain under the Unlicense
([upstream license](https://github.com/frictionlessdata/datapackage/blob/da3526c4ed19563620d6a5e33ea55db6234cc411/LICENSE.md)).

When updating ODCS, verify that each retained post-release snapshot for a supported API version is present on [upstream main](https://github.com/bitol-io/open-data-contract-standard/tree/main/schema). Copy the schema bytes from a commit-pinned source, keep previous versions, and register the date, API version, commit, URL and checksum. The November 17 relationship correction remains on upstream `dev` and is excluded from the bundled official revisions.

Run `pwsh .github/scripts/export-odcs-validation-inventory.ps1`
to regenerate `docs/odcs-schema-assertions.tsv` for the latest bundled revision from schema objects (including
definitions and applicator branches, excluding examples and defaults). It records
every assertion, reference and applicator occurrence. Update the version policy, hashes, discrepancy matrix and
regressions together; do not silently replace the schema with a newer `latest`.
