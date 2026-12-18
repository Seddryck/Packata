# Document reference resolution

The application reference infrastructure is preparation for Bitol RFC-0073, reviewed at
[revision 0c9d89708f4956842e9fb922db5ae61ec56771f1](https://github.com/bitol-io/tsc/blob/0c9d89708f4956842e9fb922db5ae61ec56771f1/rfcs/0073-references.md).
The RFC is an early draft. Its pending decisions include floating references, latest,
unresolved references, structured fields, integrity assertions and version ranges.

## Dialects

- Experimental RFC-0032 semantic-definition imports continue to use local YAML or JSON
  locators, optional exact version or latest, and legacy escaped fragments. Existing
  name fallback remains available after ID lookup. A fragment-only link refers to the
  document containing the link.
- External Expressif CSV projections continue to select a physical ODCS asset by stable
  schema ID. They share the local locator and bounded document retrieval.
- The internal stable-property dialect selects a single ODCS property by explicit object
  and property IDs, including nested properties and items. It supports the proposed
  property-level spelling such as
  ./source.odcs.yaml@1.2.0#/schema/measurements/properties/activePower.
  The property binder accepts exactly one transformSourceObjects entry and validates
  the source version before selection. Unit conversion execution is tracked in #904.

The version assertion checks the retrieved document. It never changes the retrieval
location. The existing optional v prefix and latest behavior are preserved. Legacy
fragment escaping and native serialization retain their existing semantics. No global
version grammar or floating-reference warning is introduced.

## Extension and security boundaries

DocumentReference retains the original spelling, dialect, locator, version and fragment.
IDocumentReferenceDialect supplies parsing, version checks, and target selection.
DocumentReferenceResolver accepts explicit locator and retrieval delegates. The normal
local resolver rejects absolute paths, URI schemes and registry IDs. LocalDefinitionSources
provides per-operation cached YAML/JSON snapshots, limits on byte and document counts,
and rejects network shares and linked files/directories. Relative paths resolve against
the declaring descriptor, including imported descriptors. Chain callers can supply an
active target set for cycle detection.

Future ODPS port, taxonomy, lineage and single-artifact adapters can supply format-specific
identity and reference semantics using the same pipeline. Data Package references retain
their existing native syntax. At the repository's pinned
[Apache Ossie revision 4d70c2a1e8ad6675fa8d0819a7c8bf061997e3d1](https://github.com/apache/ossie/blob/4d70c2a1e8ad6675fa8d0819a7c8bf061997e3d1/core-spec/spec.md),
the core specification defines standalone model documents and does not specify cross-model
references. An independent test dialect demonstrates relative retrieval without assuming
Ossie uses Bitol version or fragment rules.
