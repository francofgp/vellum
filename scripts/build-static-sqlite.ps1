#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Downloads the pinned official SQLite amalgamation, verifies its SHA-256 checksum,
    and compiles it into a static Windows library (e_sqlite3.lib) for Native AOT DirectPInvoke.
#>
[CmdletBinding()]
param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Rid = "win-x64",

    [string]$WorkDir = "",

    [string]$OutputPath = "",

    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Microsoft.PowerShell.Core\Import-Module Microsoft.PowerShell.Management -ErrorAction Stop
Microsoft.PowerShell.Core\Import-Module Microsoft.PowerShell.Utility -ErrorAction Stop

$SqliteVersion = "3.55.0"
$AmalgamationName = "sqlite-amalgamation-3550000"
$DownloadUrl = "https://www.sqlite.org/2026/$AmalgamationName.zip"
$ExpectedSha256 = "c3408626159420e3096ff78825648787eb92e3e1250ecbae1ea096cfeb1fd782"

$CompileDefines = @(
    "SQLITE_ENABLE_FTS5"
    "SQLITE_ENABLE_JSON1"
    "SQLITE_ENABLE_COLUMN_METADATA"
    "SQLITE_THREADSAFE=1"
    "SQLITE_OMIT_LOAD_EXTENSION"
    "SQLITE_DQS=0"
)

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($WorkDir)) {
    $WorkDir = Join-Path $RepoRoot ".sqlite-build"
}
$WorkDir = [System.IO.Path]::GetFullPath($WorkDir)

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path (Join-Path $WorkDir $Rid) "e_sqlite3.lib"
}
$OutputPath = [System.IO.Path]::GetFullPath($OutputPath)

$OutputDir = Split-Path -Parent $OutputPath
$BuildInfoPath = "$OutputPath.buildinfo"
$StubsSourceFile = Join-Path $PSScriptRoot "sqlite3_omit_load_ext_stubs.c"
if (-not (Test-Path -LiteralPath $StubsSourceFile)) {
    throw "Missing companion stubs file: $StubsSourceFile"
}
$StubsHash = (Get-FileHash -LiteralPath $StubsSourceFile -Algorithm SHA256).Hash.ToLowerInvariant()
$ExpectedBuildInfo = "version=$SqliteVersion;rid=$Rid;sha256=$ExpectedSha256;stubs=$StubsHash;defines=$($CompileDefines -join ',')"

if (-not $Force -and (Test-Path -LiteralPath $OutputPath) -and (Test-Path -LiteralPath $BuildInfoPath)) {
    $ExistingBuildInfo = (Get-Content -LiteralPath $BuildInfoPath -Raw).Trim()
    if ($ExistingBuildInfo -eq $ExpectedBuildInfo) {
        Write-Host "Static SQLite $SqliteVersion ($Rid) is already up to date: $OutputPath"
        return
    }
}

New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$ZipPath = Join-Path $WorkDir "$AmalgamationName.zip"
$NeedDownload = $true

if (Test-Path -LiteralPath $ZipPath) {
    $ExistingHash = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($ExistingHash -eq $ExpectedSha256) {
        $NeedDownload = $false
        Write-Host "Using verified cached archive: $ZipPath"
    }
    else {
        Write-Warning "Cached archive checksum mismatch ($ExistingHash != $ExpectedSha256); re-downloading."
        Remove-Item -LiteralPath $ZipPath -Force
    }
}

if ($NeedDownload) {
    Write-Host "Downloading SQLite $SqliteVersion amalgamation from $DownloadUrl ..."
    $ProgressPreference = "SilentlyContinue"
    Invoke-WebRequest -Uri $DownloadUrl -OutFile $ZipPath -UseBasicParsing
    $ActualHash = (Get-FileHash -LiteralPath $ZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($ActualHash -ne $ExpectedSha256) {
        Remove-Item -LiteralPath $ZipPath -Force
        throw "SHA-256 verification failed for $ZipPath. Expected: $ExpectedSha256, Actual: $ActualHash"
    }
    Write-Host "Verified SHA-256: $ActualHash"
}

$ExtractDir = Join-Path $WorkDir $AmalgamationName
$SourceFile = Join-Path $ExtractDir "sqlite3.c"

if ($Force -or -not (Test-Path -LiteralPath $SourceFile)) {
    if (Test-Path -LiteralPath $ExtractDir) {
        Remove-Item -LiteralPath $ExtractDir -Recurse -Force
    }
    Expand-Archive -LiteralPath $ZipPath -DestinationPath $WorkDir -Force
}

if (-not (Test-Path -LiteralPath $SourceFile)) {
    throw "Expected SQLite amalgamation source at '$SourceFile' after extracting '$ZipPath'."
}

$VsWherePath = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path -LiteralPath $VsWherePath)) {
    throw "vswhere.exe not found at '$VsWherePath'. Install Visual Studio C++ build tools."
}

$ToolsComponent = if ($Rid -eq "win-arm64") {
    "Microsoft.VisualStudio.Component.VC.Tools.ARM64"
}
else {
    "Microsoft.VisualStudio.Component.VC.Tools.x86.x64"
}

$VsInstallPath = (& $VsWherePath -latest -prerelease -products * -requires $ToolsComponent -property installationPath | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($VsInstallPath)) {
    throw "Failed to locate Visual Studio installation with component '$ToolsComponent'."
}

$VcVarsAll = Join-Path $VsInstallPath "VC\Auxiliary\Build\vcvarsall.bat"
if (-not (Test-Path -LiteralPath $VcVarsAll)) {
    throw "vcvarsall.bat not found at '$VcVarsAll'."
}

$HostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
$HostVcArch = if ($HostArch -eq "arm64") { "arm64" } else { "amd64" }
$TargetVcArch = if ($Rid -eq "win-arm64") { "arm64" } else { "amd64" }
$VcVarsArch = if ($HostVcArch -eq $TargetVcArch) { $TargetVcArch } else { "${HostVcArch}_${TargetVcArch}" }

$ObjPath = Join-Path $OutputDir "sqlite3.obj"
$StubsObjPath = Join-Path $OutputDir "sqlite3_omit_load_ext_stubs.obj"
$DefineFlags = ($CompileDefines | ForEach-Object { "/D$_" }) -join " "

$BatchPath = Join-Path $OutputDir "compile-sqlite.cmd"
$BatchContent = @"
@echo off
setlocal
call "$VcVarsAll" $VcVarsArch >nul || exit /b 1
cl.exe /nologo /c /O2 /MT /DNDEBUG /utf-8 /W0 $DefineFlags /Fo"$ObjPath" "$SourceFile" || exit /b 1
cl.exe /nologo /c /O2 /MT /DNDEBUG /utf-8 /W4 /WX /I"$ExtractDir" /Fo"$StubsObjPath" "$StubsSourceFile" || exit /b 1
lib.exe /nologo /OUT:"$OutputPath" "$ObjPath" "$StubsObjPath" || exit /b 1
"@

[System.IO.File]::WriteAllText($BatchPath, $BatchContent, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "Compiling SQLite $SqliteVersion ($Rid / $VcVarsArch) with MSVC..."
& cmd.exe /d /c "`"$BatchPath`""
if ($LASTEXITCODE -ne 0) {
    throw "Static SQLite compilation failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path -LiteralPath $OutputPath) -or (Get-Item -LiteralPath $OutputPath).Length -eq 0) {
    throw "Static SQLite archive was not created or is empty: $OutputPath"
}

[System.IO.File]::WriteAllText($BuildInfoPath, "$ExpectedBuildInfo`n", (New-Object System.Text.UTF8Encoding($false)))
$SizeKiB = [math]::Round((Get-Item -LiteralPath $OutputPath).Length / 1024.0, 1)
Write-Host "Built static SQLite $SqliteVersion ($Rid): $OutputPath ($SizeKiB KiB)"
