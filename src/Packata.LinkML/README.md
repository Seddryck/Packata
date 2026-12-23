# Native LinkML

The baseline is linkml-model v1.11.0, commit 051e945bb8d64ffd60639c666615ace88d561e2f.
The official generated JSON Schema and built-in types are vendored unchanged in Schema/ with upstream license attribution.
Handwritten read-only typed views expose schema, class, slot, enum, type, prefix, subset, unique key and permissible value declarations.
All other properties are available as JSON elements, preserving their structure, scalar type and presence.
Keyed declarations retain their keys and reject conflicting explicit names.
Serialization leaves the caller's stream open and adds no defaults or imports.

Explicit LinkMLValidator.Validate uses the official pinned generated JSON Schema in strict mode. Unknown properties are retained during serialization and rejected by strict validation in declared metamodel objects. Permissive validation allows extensions and reports their unevaluated status. Singleton metadata list shorthand is normalized in a temporary JSON tree. Import resolution and derivation are unevaluated by this structural profile.

LinkMLSchemaView resolves local documents and the bundled linkml:types import. Earlier imports take precedence over later ones, and local declarations override imported declarations with a warning. A caller may inject an import resolver. Effective slots support class inheritance, class mixins, attributes, global slots and direct slot_usage and slot-level inheritance. Numeric inherited bounds are intersected. Distinct inherited patterns and incompatible ranges are diagnosed.

Infer one class using packata schema infer model.yaml --input-format linkml --class Reading --asset readings --output-format odcs -o readings.odcs.yaml. The application projection supports scalar ranges, closed enumerations, inline objects and explicit inline lists. Unsupported slot properties produce errors by default. Use --allow-loss to explicitly accept reported projection or descriptor-target losses.

Export one canonical asset with packata schema export contract.yaml --asset readings --output-format linkml -o schema.linkml.yaml. YAML is the default; --profile json selects JSON. --schema-name supplies the class and schema name and --schema-namespace supplies an explicit absolute schema URI. The generated default identity is a local URN.

Canonical DataAsset.Semantics and DataField.Semantics retain explicit concepts and directed exact, close, broad, narrow and related mappings, with unresolved lexical identifiers, model revision and source paths. ODCS uses the packata-vendor semanticReferences custom property, and DPv2 uses packata:semanticReferences. Both carry a JSON string containing the typed metadata. Presence of that declaration opts into semantic metadata; adapters can disable the binding. LinkML export emits explicit expanded references and diagnoses omitted unresolved or custom mappings.

Reference-model conformance is opt-in: packata contract validate contract.yaml --model model.yaml --model-format linkml --model-class Reading --model-field measured=power. Explicit shared concept identity or direct exact mappings may supply bindings instead. --model-slot selects explicit projection obligations; otherwise mandatory slots of the complete class apply. --allow-unit-conversion admits supported UCUM conversions. Unknown and nonconformant results exit 1; --output-format json returns findings and model revision. Nested semantic binding and converted numeric bounds are unresolved by this initial profile.
