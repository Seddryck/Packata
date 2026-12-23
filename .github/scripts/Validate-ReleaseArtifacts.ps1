[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Version,

    [Parameter(Mandatory)]
    [string] $NuGetDirectory,

    [Parameter(Mandatory)]
    [string] $ReleaseDirectory
)

$ErrorActionPreference = 'Stop'

$packageIds = @(
    'Packata.Arrow',
    'Packata.Http',
    'Packata.Http.Arrow',
    'Packata.Core',
    'Packata.Database',
    'Packata.DataPackage',
    'Packata.ExtendedTypes',
    'Packata.Measurements',
    'Packata.ResourceReaders',
    'Packata.ResourceReaders.Database',
    'Packata.ResourceReaders.Excel',
    'Packata.ResourceReaders.FixedWidth',
    'Packata.ResourceReaders.KeyValue',
    'Packata.ResourceReaders.Ndjson',
    'Packata.ResourceReaders.Avro',
    'Packata.ResourceReaders.Parquet',
    'Packata.ResourceReaders.WebLogs',
    'Packata.Provisioners',
    'Packata.Provisioners.Arrow',
    'Packata.Storages',
    'Packata.OpenDataContract',
    'Packata.OpenLineage',
    'Packata.Ossie',
    'Packata.LinkML',
    'Packata.Rules.Expressif',
    'Packata.Rules.Sql'
)
$frameworks = @('net8.0', 'net9.0', 'net10.0')

function Assert-Condition {
    param(
        [Parameter(Mandatory)]
        [bool] $Condition,

        [Parameter(Mandatory)]
        [string] $Message
    )

    if (-not $Condition) {
        throw $Message
    }
}

$packages = @(Get-ChildItem -LiteralPath $NuGetDirectory -Filter '*.nupkg' -File)
$symbolPackages = @(Get-ChildItem -LiteralPath $NuGetDirectory -Filter '*.snupkg' -File)

Assert-Condition ($packages.Count -eq $packageIds.Count) "Expected $($packageIds.Count) NuGet packages, found $($packages.Count)."
Assert-Condition ($symbolPackages.Count -eq $packageIds.Count) "Expected $($packageIds.Count) symbol packages, found $($symbolPackages.Count)."

foreach ($packageId in $packageIds) {
    $packagePath = Join-Path $NuGetDirectory "$packageId.$Version.nupkg"
    $symbolPath = Join-Path $NuGetDirectory "$packageId.$Version.snupkg"

    Assert-Condition (Test-Path -LiteralPath $packagePath -PathType Leaf) "Missing package '$packagePath'."
    Assert-Condition (Test-Path -LiteralPath $symbolPath -PathType Leaf) "Missing symbol package '$symbolPath'."

    $archive = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $packagePath))
    try {
        $entries = @($archive.Entries.FullName)
        Assert-Condition ($entries -contains "$packageId.nuspec") "Package '$packageId' has no matching nuspec."

        foreach ($framework in $frameworks) {
            Assert-Condition ($entries -contains "lib/$framework/$packageId.dll") "Package '$packageId' has no assembly for '$framework'."
        }

        if ($packageId -eq 'Packata.Ossie') {
            Assert-Condition ($entries -contains 'NOTICE') "Package '$packageId' is missing the Apache Ossie notice."
        }

        if ($packageId -eq 'Packata.ExtendedTypes') {
            foreach ($file in "$packageId.targets", "$packageId.readerbindings.json") {
                Assert-Condition ($entries -contains "buildTransitive/$file") "Package '$packageId' is missing 'buildTransitive/$file'."
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}

$schemaArchivePath = Join-Path $ReleaseDirectory "schemas-$Version.zip"
if (Test-Path -LiteralPath $schemaArchivePath -PathType Leaf) {
    $expectedSchemas = @('tabledialect.json', 'tableschema.json', 'dataresource.json', 'datapackage.json')
    $schemaArchive = [System.IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $schemaArchivePath))
    try {
        $schemaEntries = @($schemaArchive.Entries.FullName)
        Assert-Condition ($schemaEntries.Count -gt 0) 'The schema archive is empty.'
        foreach ($schema in $schemaEntries) {
            Assert-Condition ($schema -in $expectedSchemas) "Schema archive contains unexpected entry '$schema'."
        }
    }
    finally {
        $schemaArchive.Dispose()
    }

    Write-Host "Validated $($packages.Count) packages, $($symbolPackages.Count) symbol packages, and the schema archive for version $Version."
}
else {
    Write-Host "Validated $($packages.Count) packages and $($symbolPackages.Count) symbol packages for version $Version; no delta schemas were generated."
}
