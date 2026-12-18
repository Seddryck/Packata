param([Parameter(Mandatory)][string] $Version)

$ErrorActionPreference = 'Stop'
$base = "https://raw.githubusercontent.com/qudt/qudt-public-repo/v$Version/src/main/rdf/vocab"
$units = (Invoke-WebRequest "$base/unit/VOCAB_QUDT-UNITS-ALL.ttl").Content
$kinds = (Invoke-WebRequest "$base/quantitykinds/VOCAB_QUDT-QUANTITY-KINDS-ALL.ttl").Content
$unitRecords = [regex]::Matches($units, '(?ms)^unit:(\S+)\r?\n(.*?)(?=^(?:unit:|vaem:|<http)|\z)')
$kindRecords = [regex]::Matches($kinds, '(?ms)^quantitykind:(\S+)\r?\n(.*?)(?=^(?:quantitykind:|vaem:|<http)|\z)')
if ($unitRecords.Count -eq 0 -or $kindRecords.Count -eq 0) { throw 'QUDT vocabulary layout is unsupported.' }

$unitRecords | ForEach-Object {
    $id = $_.Groups[1].Value
    $body = $_.Groups[2].Value
    $codes = [regex]::Matches($body, '(?m)^  qudt:ucumCode "([^"\r\n]+)"\^\^qudt:UCUMcs')
    $kinds = [regex]::Matches($body, '(?m)^  qudt:(?:hasQuantityKind|unitForQuantityKind) quantitykind:([^ ;\r\n]+)')
    $dimension = [regex]::Match($body, '(?m)^  qudt:hasDimensionVector qkdv:([^ ;\r\n]+)').Groups[1].Value
    $codeList = $codes | ForEach-Object { $_.Groups[1].Value } | Join-String -Separator '|'
    $kindList = $kinds | ForEach-Object { $_.Groups[1].Value } | Join-String -Separator '|'
    (@($id, $codeList, $kindList, $dimension) | ForEach-Object { if ([string]::IsNullOrEmpty($_)) { '-' } else { $_ } }) -join "`t"
} | Set-Content -LiteralPath (Join-Path $PSScriptRoot "qudt-$Version-units.tsv")

$kindRecords | ForEach-Object {
    $id = $_.Groups[1].Value
    $dimension = [regex]::Match($_.Groups[2].Value, '(?m)^  qudt:hasDimensionVector qkdv:([^ ;\r\n]+)').Groups[1].Value
    (@($id, $dimension) | ForEach-Object { if ([string]::IsNullOrEmpty($_)) { '-' } else { $_ } }) -join "`t"
} | Set-Content -LiteralPath (Join-Path $PSScriptRoot "qudt-$Version-quantitykinds.tsv")
