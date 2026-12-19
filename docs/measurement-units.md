---
title: Measurement units and conversion
parent: Reference
permalink: /measurement-units/
---

# Measurement units and conversion

A numeric field or ODCS measure can explicitly declare any of three independent measurement properties. The `unit` is a case-sensitive UCUM code. `unitReference` and `quantityKind` are absolute semantic vocabulary URIs, with offline QUDT support. Packata maps these declarations to `MeasurementDescriptor` in the canonical model.

## Declarations

ODCS v3.2 uses vendor-qualified custom properties.

```yaml
- name: torque
  logicalType: number
  customProperties:
    - {vendor: packata, property: unit, value: N.m}
    - {vendor: packata, property: unitReference, value: 'http://qudt.org/vocab/unit/N-M'}
    - {vendor: packata, property: quantityKind, value: 'http://qudt.org/vocab/quantitykind/Torque'}
```

Data Package v2 uses extensions on the field itself.

```json
{
  "name": "torque",
  "type": "number",
  "packata:unit": "N.m",
  "packata:unitReference": "http://qudt.org/vocab/unit/N-M",
  "packata:quantityKind": "http://qudt.org/vocab/quantitykind/Torque"
}
```

Declarations activate measurement mapping automatically. ODCS selectors can be configured through `mapping.odcs.field.unit`, `mapping.odcs.field.unitReference` and `mapping.odcs.field.quantityKind`. The equivalent Data Package settings select replacements in `packata:customProperties`. The C# mapping options also support disabled selectors and a caller-supplied offline `MeasurementVocabulary`. The native contract retains the declared properties, including their vendor. Existing RFC-0069 and SLA unit handling uses its own profile.

## Explicit transformation

The source field and target field each declare their unit. A source schema object and property need stable IDs. For example, `source.odcs.yaml` describes a CSV source with the following schema:

```yaml
schema:
  - name: measurements
    id: measurements
    properties:
      - name: activePower
        id: activePower
        logicalType: number
        customProperties:
          - {vendor: packata, property: unit, value: kW}
```

The target declares an explicit transformation:

```yaml
schema:
  - name: convertedMeasurements
    properties:
      - name: power
        logicalType: number
        logicalTypeOptions: {precision: 12, scale: 3}
        customProperties:
          - {vendor: packata, property: unit, value: MW}
        transformSourceObjects:
          - './source.odcs.yaml#/schema/measurements/properties/activePower'
        transformLogic: ucum::unit-conversion
```

`packata data preview target.odcs.yaml --asset convertedMeasurements` reads the conversion from the source binding. `packata data serve target.odcs.yaml --asset convertedMeasurements --binding 0 --formats ndjson` streams the same projection. When publishing decimal values over HTTP, declare the target precision and scale required by the existing decimal encoder. `unit::conversion` is also accepted as a spelling of the operation. A local property reference starts with `#/schema/<schema-id>/properties/<property-id>`. An external reference starts with a relative YAML or JSON file path followed by the same fragment. JSON Pointer escapes apply to the IDs. A source contract can be version-pinned with `@version` before the fragment.

Each conversion requires a single numeric physical source property. Multiple computed fields can share a source asset and reader. Input property names may differ from output names. Source paths are relative to the referenced descriptor. Cyclic and chained computed projections, ambiguous IDs, incompatible dimensions, missing units and unsupported source bindings produce binding diagnostics. Null inputs yield null outputs. Other fields can pass through normally. Measurement declarations alone do not rescale values.

## Supported conversions and precision

Packata pins the standalone Fhir.Metrics **1.4.0** package, with bundled **UCUM 1.9** definitions (revision 16410). The adapter uses canonical quantities from this library for multiplicative conversion, including `km/h` to `m/s`, `%` to `1`, and the case-sensitive international foot, yard, mile and avoirdupois pound. Fhir.Metrics does not implement reverse conversion directly, so the adapter compares canonical dimensions and derives the ratio of canonical scales. It normalizes the library's dimensionless representations. Absolute `Cel`, `K` and `[degF]` use verified affine formulas. Temperature differences use scale only when both fields explicitly declare the QUDT `TemperatureDifference` kind. A difference paired with an absolute or unspecified temperature is rejected.

Conversions are compiled at field binding. Scale and offset use .NET decimal precision. Decimal targets compute using decimal arithmetic and floating-point targets use their CLR precision. Repeating ratios are subject to that representation's precision. Integer targets reject fractional results. Overflow and invalid row values are reported with the property and units. Existing output encoding policies continue to apply. Parenthesized nested UCUM terms and unsupported special or nonlinear conversions (for instance `B[W]` to `W`) are rejected. This is a supported UCUM subset.

## Semantic validation and vocabulary

Packata includes an offline projection of the QUDT **3.5.5** unit and quantity-kind vocabularies from the `v3.5.5` tag of [qudt-public-repo](https://github.com/qudt/qudt-public-repo/tree/v3.5.5). The projected records contain unit identities, case-sensitive UCUM cross-references, quantity-kind identities and dimension vectors. The source artifacts are `src/main/rdf/vocab/unit/VOCAB_QUDT-UNITS-ALL.ttl` and `src/main/rdf/vocab/quantitykinds/VOCAB_QUDT-QUANTITY-KINDS-ALL.ttl`. They are licensed under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). See the snapshot provenance in the measurement project.

Where there is one reliable cross-reference, equivalent declarations must have the same dimension, scale and offset. A compatible unit with a different scale or offset is not equivalent. A known quantity kind with a different dimension is an error. When evidence cannot establish a semantic relationship, Packata reports an unverified relationship and preserves the declarations. Unknown URIs and unsupported vocabularies are reported without network access. Recognized QUDT identities can be declared even when numerical conversion is unsupported. UCUM results use Fhir.Metrics; QUDT metadata does not supply numerical conversion coefficients.
