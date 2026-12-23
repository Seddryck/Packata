# Native LinkML

The baseline is linkml-model v1.11.0, commit 051e945bb8d64ffd60639c666615ace88d561e2f.
The official generated JSON Schema and built-in types are vendored unchanged in Schema/ with upstream license attribution.
Handwritten read-only typed views expose schema, class, slot, enum, type, prefix, subset, unique key and permissible value declarations.
All other properties are available as JSON elements, preserving their structure, scalar type and presence.
Keyed declarations retain their keys and reject conflicting explicit names.
Serialization leaves the caller's stream open and adds no defaults or imports.
