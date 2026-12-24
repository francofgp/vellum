#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Verifies a published standalone Vellum Windows binary (and optional release archive):
    - Zero loose native SQLite dynamic libraries in the publish directory
    - Strictly one executable file ('vellum.exe') in the release archive (if provided)
    - Functional smoke checks in an isolated temporary Library Directory:
      --version, doctor --json (healthy + FTS5 + static SQLite), completions, catalog import + search.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$BinaryPath,

    [string]$ExpectedVersion = "",

    [string]$PublishDir = "",

    [string]$ArchivePath = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Microsoft.PowerShell.Core\Import-Module Microsoft.PowerShell.Management -ErrorAction Stop
Microsoft.PowerShell.Core\Import-Module Microsoft.PowerShell.Utility -ErrorAction Stop

$FullBinaryPath = [System.IO.Path]::GetFullPath($BinaryPath)
if (-not (Test-Path -LiteralPath $FullBinaryPath)) {
    throw "Binary not found: $FullBinaryPath"
}

if (-not [string]::IsNullOrWhiteSpace($PublishDir)) {
    $FullPublishDir = [System.IO.Path]::GetFullPath($PublishDir)
    $sidecars = @(Get-ChildItem -LiteralPath $FullPublishDir -Recurse -File | Where-Object {
        $_.Name -like "*sqlite3*.dll" -or $_.Name -like "*sqlite3*.so*" -or $_.Name -like "*sqlite3*.dylib"
    })
    if ($sidecars.Count -gt 0) {
        $names = ($sidecars | ForEach-Object { $_.FullName }) -join ", "
        throw "Found loose native SQLite dynamic libraries in '$FullPublishDir': $names"
    }

    $allFiles = @(Get-ChildItem -LiteralPath $FullPublishDir -Recurse -File)
    if ($allFiles.Count -ne 1 -or $allFiles[0].Name -ne "vellum.exe") {
        $names = ($allFiles | ForEach-Object { $_.Name }) -join ", "
        throw "Expected strictly one file ('vellum.exe') in '$FullPublishDir', found $($allFiles.Count): $names"
    }
}

if (-not [string]::IsNullOrWhiteSpace($ArchivePath)) {
    $FullArchivePath = [System.IO.Path]::GetFullPath($ArchivePath)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($FullArchivePath)
    try {
        $entries = @($zip.Entries | Where-Object { -not $_.FullName.EndsWith("/") -and -not $_.FullName.EndsWith("\") })
        if ($entries.Count -ne 1 -or $entries[0].FullName -ne "vellum.exe") {
            $names = ($entries | ForEach-Object { $_.FullName }) -join ", "
            throw "Expected release archive '$FullArchivePath' to contain strictly 'vellum.exe', found: $names"
        }
    }
    finally {
        $zip.Dispose()
    }
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("vellum-smoke-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $dataDir = Join-Path $tempDir "library"

    Write-Host "[smoke] Checking --version..."
    $versionOut = (& $FullBinaryPath --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($versionOut)) {
        throw "--version failed (exit=$LASTEXITCODE, output='$versionOut')."
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedVersion) -and $versionOut -ne $ExpectedVersion) {
        throw "Expected --version '$ExpectedVersion', got '$versionOut'."
    }
    Write-Host "[smoke] Version OK: $versionOut"

    Write-Host "[smoke] Checking doctor --json..."
    $doctorJson = (& $FullBinaryPath doctor --data-dir $dataDir --json | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "doctor --json failed with exit code $LASTEXITCODE. Output: $doctorJson"
    }
    $doctor = $doctorJson | ConvertFrom-Json
    if (-not $doctor.healthy -or -not $doctor.fts5_available) {
        throw "doctor report was unhealthy or lacked FTS5: $doctorJson"
    }
    if ($doctor.sqlite_version -ne "3.55.0") {
        throw "Expected statically linked SQLite 3.55.0, got '$($doctor.sqlite_version)'."
    }
    Write-Host "[smoke] Doctor OK: SQLite $($doctor.sqlite_version) FTS5"

    Write-Host "[smoke] Checking completions..."
    foreach ($shell in @("pwsh", "bash")) {
        $compOut = (& $FullBinaryPath completions $shell | Out-String)
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($compOut)) {
            throw "completions $shell failed (exit=$LASTEXITCODE)."
        }
    }
    Write-Host "[smoke] Completions OK"

    Write-Host "[smoke] Checking temp-dir catalog import + search..."
    $fixturePath = Join-Path $tempDir "works.jsonl"
    $fixtureLines = @(
        '{"id":"w1","title":"The Art of Computer Programming","authors":"Donald E. Knuth","year":1968,"doi":"10.1000/vellum-smoke-1"}'
        '{"id":"w2","title":"R\u00e9sum\u00e9s of Distributed Indexing","authors":"Ada Lovelace","year":2024,"doi":"10.1000/vellum-smoke-2"}'
    )
    [System.IO.File]::WriteAllLines($fixturePath, $fixtureLines, (New-Object System.Text.UTF8Encoding($false)))

    $importJson = (& $FullBinaryPath catalog import $fixturePath --name smoke --data-dir $dataDir --json | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "catalog import failed (exit=$LASTEXITCODE): $importJson"
    }
    $importObj = $importJson | ConvertFrom-Json
    if ($importObj.works_imported -ne 2) {
        throw "Expected 2 imported works, got $($importObj.works_imported)."
    }

    $searchJson = (& $FullBinaryPath search "knuth" --catalog smoke --data-dir $dataDir --json | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "search failed (exit=$LASTEXITCODE): $searchJson"
    }
    $searchObj = $searchJson | ConvertFrom-Json
    if ($searchObj.hits.Count -ne 1 -or $searchObj.hits[0].doi -ne "10.1000/vellum-smoke-1") {
        throw "Unexpected search result for 'knuth': $searchJson"
    }

    $diacriticJson = (& $FullBinaryPath search "resumes" --catalog smoke --data-dir $dataDir --json | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "diacritic search failed (exit=$LASTEXITCODE): $diacriticJson"
    }
    $diacriticObj = $diacriticJson | ConvertFrom-Json
    if ($diacriticObj.hits.Count -ne 1 -or $diacriticObj.hits[0].doi -ne "10.1000/vellum-smoke-2") {
        throw "Unexpected diacritic FTS5 search result: $diacriticJson"
    }

    $doiJson = (& $FullBinaryPath search "10.1000/vellum-smoke-1" --catalog smoke --data-dir $dataDir --json | Out-String)
    if ($LASTEXITCODE -ne 0) {
        throw "exact DOI search failed (exit=$LASTEXITCODE): $doiJson"
    }
    $doiObj = $doiJson | ConvertFrom-Json
    if ($doiObj.hits.Count -ne 1 -or $doiObj.hits[0].title -ne "The Art of Computer Programming") {
        throw "Unexpected exact DOI search result: $doiJson"
    }

    Write-Host "[smoke] All release binary smoke checks PASSED."
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
