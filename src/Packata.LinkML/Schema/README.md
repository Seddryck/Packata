# Pinned LinkML metamodel

The source is https://github.com/linkml/linkml-model/tree/051e945bb8d64ffd60639c666615ace88d561e2f (v1.11.0). The files are copied unmodified from the upstream paths below. The accompanying NOTICE contains the upstream license.

| Artifact | Upstream path | SHA-256 |
| --- | --- | --- |
| meta.schema.json | linkml_model/jsonschema/meta.schema.json | 0d8856011752877f4d82e630c7cfbe89a452b42ef3a4474eaa88a4daa3f46f93 |
| types.yaml | linkml_model/model/schema/types.yaml | 1c79b264397bec0eadb404d22e9b163458f1b889809b3b482ecc39c98743fe00 |

Coverage profile:

| Metamodel constructs | Native model | Structural validation | Effective projection |
| --- | --- | --- | --- |
| Schema, classes, global slots, attributes, slot_usage | Typed views and asserted JSON | Pinned schema | Supported subset |
| Types, enums, permissible values | Typed views and asserted JSON | Pinned schema | Built-ins, named scalar typeof chains and finite string enums |
| Prefixes, subsets, unique keys | Typed views and asserted JSON | Pinned schema | Prefix URI expansion; relational key semantics require explicit policies |
| Units, annotations, examples, mapping metadata | Typed views and asserted JSON | Pinned schema | Explicit UCUM/QUDT and supported semantic mappings |
| Rule expressions, advanced ranges and dynamic domains | Retained structurally | Pinned schema where expressed | Unsupported projection is diagnosed |

The library uses handwritten read-only declarations because the generated schema has extensive recursive advanced metamodel features. Native JSON preserves those features while typed access is limited to the supported profile. No code generator is needed at runtime.

The generated JSON Schema accepts extra root properties and requires arrays for multivalued notes. Packata evaluates an isolated in-memory strict derivative with a closed root, or an explicitly requested permissive derivative with extension coverage diagnostics. Scalar shorthand for selected list properties is normalized before evaluation. The vendored artifact and asserted document remain unchanged.

Development interoperability check: linkml-runtime 1.11.0rc2 (the runtime pinned by the upstream metamodel release) loaded the inherited-slot fixture from ResolutionTests and matched its class-induced code slot, including base required=false, derived required=true and range string. This is a representative comparison; additional metamodel and derivation features require further interoperability fixtures.
