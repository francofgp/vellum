#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Installs Vellum as a standalone single-binary executable on Windows.

.DESCRIPTION
    Detects Windows CPU architecture (x64 or arm64), downloads the matching
    release archive and SHA256SUMS from GitHub Releases (or -BaseUrl), verifies
    the SHA-256 checksum strictly before extraction, installs vellum.exe into
    -InstallDir (default: %LOCALAPPDATA%\vellum\bin), and updates the user PATH.

.EXAMPLE
    irm https://github.com/francofgp/vellum/releases/latest/download/install.ps1 | iex

.EXAMPLE
    & .\install.ps1 -Version v0.1.0 -InstallDir "$env:LOCALAPPDATA\vellum\bin"
#>
[CmdletBinding()]
param(
    [string]$Version = $(if ($env:VELLUM_VERSION) { $env:VELLUM_VERSION } else { "latest" }),
    [string]$InstallDir = $(if ($env:VELLUM_INSTALL_DIR) { $env:VELLUM_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA "vellum\bin" }),
    [string]$Repo = $(if ($env:VELLUM_REPO) { $env:VELLUM_REPO } else { "francofgp/vellum" }),
    [string]$BaseUrl = $(if ($env:VELLUM_BASE_URL) { $env:VELLUM_BASE_URL } else { "" }),
    [switch]$NoPathUpdate
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

Microsoft.PowerShell.Core\Import-Module Microsoft.PowerShell.Management -ErrorAction Stop
Microsoft.PowerShell.Core\Import-Module Microsoft.PowerShell.Utility -ErrorAction Stop

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
}
catch {
}

function Get-VellumRid {
    $arch = $null
    try {
        $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    }
    catch {
        $arch = ""
    }

    if ([string]::IsNullOrWhiteSpace($arch)) {
        $envArch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
        $arch = if ($envArch) { $envArch.ToLowerInvariant() } else { "" }
    }

    switch ($arch) {
        "x64"   { return "win-x64" }
        "amd64" { return "win-x64" }
        "arm64" { return "win-arm64" }
        default { throw "Unsupported Windows architecture '$arch'. Vellum ships Windows binaries for x64 and arm64." }
    }
}

function Resolve-VellumReleaseTag {
    param(
        [string]$RequestedVersion,
        [string]$Repository,
        [string]$OverrideBaseUrl
    )

    if (-not [string]::IsNullOrWhiteSpace($RequestedVersion) -and $RequestedVersion -ne "latest") {
        if ($RequestedVersion.StartsWith("v")) {
            return $RequestedVersion
        }
        return "v$RequestedVersion"
    }

    if (-not [string]::IsNullOrWhiteSpace($OverrideBaseUrl)) {
        throw "When -BaseUrl is set, specify an explicit -Version (for example -Version v0.1.0)."
    }

    $apiUrl = "https://api.github.com/repos/$Repository/releases/latest"
    $headers = @{
        "User-Agent" = "vellum-installer"
        "Accept"     = "application/vnd.github+json"
    }

    $response = Invoke-RestMethod -Uri $apiUrl -Headers $headers -UseBasicParsing
    if (-not $response -or [string]::IsNullOrWhiteSpace($response.tag_name)) {
        throw "Could not resolve latest release tag from $apiUrl."
    }

    return [string]$response.tag_name
}

function Get-ExpectedChecksum {
    param(
        [string]$ChecksumsPath,
        [string]$FileName
    )

    $lines = Get-Content -LiteralPath $ChecksumsPath
    foreach ($line in $lines) {
        $trimmed = $line.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed) -or $trimmed.StartsWith("#")) {
            continue
        }

        if ($trimmed -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
            $hash = $Matches[1].ToLowerInvariant()
            $entryName = $Matches[2].Trim()
            if ($entryName -eq $FileName) {
                return $hash
            }
        }
    }

    throw "SHA256SUMS does not contain a checksum entry for '$FileName'."
}

function Add-DirectoryToUserPath {
    param([string]$DirectoryPath)

    $normalizedTarget = $DirectoryPath.TrimEnd('\')
    $currentUserPath = [Environment]::GetEnvironmentVariable("Path", "User")
    $segments = @()
    if (-not [string]::IsNullOrWhiteSpace($currentUserPath)) {
        $segments = @($currentUserPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    }

    $alreadyPresent = $false
    foreach ($segment in $segments) {
        if ($segment.TrimEnd('\').Equals($normalizedTarget, [System.StringComparison]::OrdinalIgnoreCase)) {
            $alreadyPresent = $true
            break
        }
    }

    if (-not $alreadyPresent) {
        $newUserPath = if ($segments.Count -eq 0) { $DirectoryPath } else { ($segments + $DirectoryPath) -join ';' }
        [Environment]::SetEnvironmentVariable("Path", $newUserPath, "User")
    }

    $processSegments = @($env:Path -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $inProcess = $false
    foreach ($segment in $processSegments) {
        if ($segment.TrimEnd('\').Equals($normalizedTarget, [System.StringComparison]::OrdinalIgnoreCase)) {
            $inProcess = $true
            break
        }
    }

    if (-not $inProcess) {
        $env:Path = "$DirectoryPath;$env:Path"
    }

    return (-not $alreadyPresent)
}

function Invoke-VellumDownload {
    param(
        [string]$Uri,
        [string]$DestinationPath
    )

    $parsedUri = [System.Uri]$Uri
    $request = [System.Net.HttpWebRequest][System.Net.WebRequest]::Create($parsedUri)
    $request.UserAgent = "vellum-installer"
    $request.AllowAutoRedirect = $true
    $request.Timeout = 120000
    $request.ReadWriteTimeout = 120000
    if ($parsedUri.IsLoopback) {
        $request.Proxy = $null
    }

    $response = $request.GetResponse()
    try {
        $responseStream = $response.GetResponseStream()
        try {
            $fileStream = [System.IO.File]::Create($DestinationPath)
            try {
                $responseStream.CopyTo($fileStream)
            }
            finally {
                $fileStream.Dispose()
            }
        }
        finally {
            $responseStream.Dispose()
        }
    }
    finally {
        $response.Dispose()
    }
}

function Get-FileSha256Hex {
    param([string]$FilePath)

    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($FilePath)
        try {
            $hashBytes = $sha256.ComputeHash($stream)
            return ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $sha256.Dispose()
    }
}

function Assert-ValidSingleExecutableArchive {
    param(
        [string]$ZipPath,
        [string]$ExpectedEntryName
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $fileEntries = @($zip.Entries | Where-Object { -not $_.FullName.EndsWith("/") -and -not $_.FullName.EndsWith("\") })
        if ($fileEntries.Count -ne 1) {
            throw "Release archive '$ZipPath' must contain strictly 1 file ('$ExpectedEntryName'), but found $($fileEntries.Count)."
        }

        $entryName = $fileEntries[0].FullName.Replace('\', '/')
        if ($entryName.Contains("..") -or $entryName.StartsWith("/") -or $entryName -ne $ExpectedEntryName) {
            throw "Release archive '$ZipPath' contains unexpected or unsafe entry '$entryName' (expected '$ExpectedEntryName')."
        }
    }
    finally {
        $zip.Dispose()
    }
}

$rid = Get-VellumRid
$tag = Resolve-VellumReleaseTag -RequestedVersion $Version -Repository $Repo -OverrideBaseUrl $BaseUrl
$semver = if ($tag.StartsWith("v")) { $tag.Substring(1) } else { $tag }
$archiveName = "vellum-$semver-$rid.zip"

$downloadRoot = if (-not [string]::IsNullOrWhiteSpace($BaseUrl)) {
    $BaseUrl.TrimEnd('/')
}
else {
    "https://github.com/$Repo/releases/download/$tag"
}

$archiveUrl = "$downloadRoot/$archiveName"
$checksumsUrl = "$downloadRoot/SHA256SUMS"

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("vellum-install-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

try {
    $ProgressPreference = "SilentlyContinue"
    $archivePath = Join-Path $tempDir $archiveName
    $checksumsPath = Join-Path $tempDir "SHA256SUMS"

    Write-Host "Downloading Vellum $tag ($rid) from $archiveUrl ..."
    Invoke-VellumDownload -Uri $archiveUrl -DestinationPath $archivePath
    Invoke-VellumDownload -Uri $checksumsUrl -DestinationPath $checksumsPath

    $expectedHash = Get-ExpectedChecksum -ChecksumsPath $checksumsPath -FileName $archiveName
    $actualHash = Get-FileSha256Hex -FilePath $archivePath
    if ($actualHash -ne $expectedHash) {
        throw "SHA-256 verification failed for '$archiveName'. Expected: $expectedHash, Actual: $actualHash"
    }
    Write-Host "Verified SHA-256: $actualHash"

    Assert-ValidSingleExecutableArchive -ZipPath $archivePath -ExpectedEntryName "vellum.exe"

    $extractDir = Join-Path $tempDir "extract"
    New-Item -ItemType Directory -Force -Path $extractDir | Out-Null
    [System.IO.Compression.ZipFile]::ExtractToDirectory($archivePath, $extractDir)

    $stagedExe = Join-Path $extractDir "vellum.exe"
    if (-not (Test-Path -LiteralPath $stagedExe)) {
        throw "Extracted archive did not produce expected binary '$stagedExe'."
    }

    $fullInstallDir = [System.IO.Path]::GetFullPath($InstallDir)
    New-Item -ItemType Directory -Force -Path $fullInstallDir | Out-Null

    $targetExe = Join-Path $fullInstallDir "vellum.exe"
    $tempTargetExe = Join-Path $fullInstallDir (".vellum-" + [Guid]::NewGuid().ToString("N") + ".tmp")
    Copy-Item -LiteralPath $stagedExe -Destination $tempTargetExe -Force
    Move-Item -LiteralPath $tempTargetExe -Destination $targetExe -Force

    $pathUpdated = $false
    if (-not $NoPathUpdate) {
        $pathUpdated = Add-DirectoryToUserPath -DirectoryPath $fullInstallDir
    }

    $installedVersion = (& $targetExe --version | Select-Object -First 1)
    if ($LASTEXITCODE -ne 0) {
        throw "Installed binary verification failed ('$targetExe --version' exited with code $LASTEXITCODE)."
    }

    Write-Host "Installed Vellum $installedVersion to $targetExe"
    if ($pathUpdated) {
        Write-Host "Added '$fullInstallDir' to your user PATH. Restart your terminal if 'vellum' is not yet recognized."
    }
}
finally {
    if (Test-Path -LiteralPath $tempDir) {
        Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
