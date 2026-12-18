# QUDT 3.5.5 vocabulary projection

The TSV files in this directory are derived from the QUDT Public Repository, tag `v3.5.5`, licensed under Creative Commons Attribution 4.0 International. The original source is https://github.com/qudt/qudt-public-repo/tree/v3.5.5 and the license is https://creativecommons.org/licenses/by/4.0/.

The unit file projects `VOCAB_QUDT-UNITS-ALL.ttl` into tab-separated unit ID, case-sensitive UCUM codes, quantity-kind IDs and dimension-vector ID. The quantity-kind file projects `VOCAB_QUDT-QUANTITY-KINDS-ALL.ttl` into ID and dimension-vector ID. Multiple values are separated by a vertical bar. No conversion coefficients are included. A hyphen indicates absent evidence.

Use `Update-QudtVocabulary.ps1 -Version 3.5.5` to regenerate the checked-in snapshot from the original release tag. Select a different snapshot explicitly in adapter mapping options via `MeasurementVocabulary` or update the embedded default's version and resource names when adopting a new release. Runtime validation never downloads vocabulary data.
