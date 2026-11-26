<#
.SYNOPSIS
Install or verify one packaged monitoring release from its signed-hash ZIP.
.DESCRIPTION
Checks the adjacent .sha256 file, extracts to a new version directory, verifies
the five role manifests, and then invokes the extracted Deploy-Monitoring.ps1.
An existing complete version directory is reused; partial or mismatched
directories are never overwritten.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageArchive,
    [string]$EnvironmentPath,
    [string]$SecretsPath = 'C:\SharePointMonitoring\deployment-secrets.json',
    [string]$InstallRoot = 'C:\SharePointMonitoring',
    [string]$ReleaseBase,
    [ValidateSet('Deploy', 'Verify', 'Rollback')]
    [string]$Action = 'Deploy',
    [string]$NodeName = $env:COMPUTERNAME,
    [string[]]$Roles,
    [string]$ReportRoot,
    [switch]$PlanOnly,
    [switch]$RequireHealthyCenter,
    [switch]$ExtractOnly,
    [int]$VerifyTimeoutSeconds = 240
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Resolve-File([string]$Path, [string]$Description) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "$Description does not exist: $Path"
    }
    $resolved = Resolve-Path -LiteralPath $Path
    if ($resolved.Provider.Name -ne 'FileSystem') {
        throw "$Description must use a filesystem path"
    }
    return $resolved.ProviderPath
}

function Read-ZipText($Archive, [string]$EntryName) {
    $entry = $Archive.GetEntry($EntryName)
    if (-not $entry) { throw "Archive is missing $EntryName" }
    if ($entry.Length -gt 1MB) { throw "Archive entry is too large: $EntryName" }
    $stream = $entry.Open()
    try {
        $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8, $true)
        return $reader.ReadToEnd()
    } finally {
        if ($reader) { $reader.Dispose() }
        $stream.Dispose()
    }
}

$archivePath = Resolve-File $PackageArchive 'release archive'
$sidecarPath = Resolve-File ($archivePath + '.sha256') 'release archive checksum'
$sidecar = (Get-Content -LiteralPath $sidecarPath -Raw).Trim()
$match = [regex]::Match($sidecar, '(?i)^([0-9a-f]{64})(?:\s|$)')
if (-not $match.Success) { throw 'Invalid release archive checksum file' }
$expectedHash = $match.Groups[1].Value.ToLowerInvariant()
$actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualHash -ne $expectedHash) {
    throw "Release archive hash mismatch. Expected $expectedHash, actual $actualHash"
}

$zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $release = (Read-ZipText $zip 'release.json') | ConvertFrom-Json
} finally {
    $zip.Dispose()
}
if (-not $release.version -or $release.version -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') {
    throw 'Archive contains an invalid release version'
}
$releaseRoles = @($release.roles)
if ($releaseRoles.Count -eq 0) { throw 'Archive release.json contains no roles' }

$InstallRoot = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\', '/')
if (-not $ReleaseBase) { $ReleaseBase = Join-Path $InstallRoot 'release' }
$ReleaseBase = [IO.Path]::GetFullPath($ReleaseBase).TrimEnd('\', '/')
$destination = Join-Path $ReleaseBase $release.version
New-Item -ItemType Directory -Path $ReleaseBase -Force | Out-Null

function Test-CompleteRelease([string]$Path) {
    $releaseFile = Join-Path $Path 'release.json'
    $deployFile = Join-Path $Path 'Deploy-Monitoring.ps1'
    $commonFile = Join-Path $Path 'tools\MonitoringRelease.Common.ps1'
    if (-not (Test-Path -LiteralPath $releaseFile -PathType Leaf) -or
        -not (Test-Path -LiteralPath $deployFile -PathType Leaf) -or
        -not (Test-Path -LiteralPath $commonFile -PathType Leaf)) {
        return $false
    }
    $existing = Get-Content -LiteralPath $releaseFile -Raw | ConvertFrom-Json
    if ($existing.version -ne $release.version) { return $false }
    . $commonFile
    foreach ($role in $releaseRoles) {
        $null = Test-MonitoringPackage -PackageDir (Join-Path $Path $role) -ExpectedVersion $release.version
    }
    return $true
}

if (Test-Path -LiteralPath $destination) {
    if (-not (Test-CompleteRelease $destination)) {
        throw "Release destination exists but is incomplete or does not match the archive: $destination"
    }
    Write-Host "verified-existing-release version=$($release.version) path=$destination"
} else {
    $temporary = Join-Path $ReleaseBase ('.extract-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $temporary -Force | Out-Null
    try {
        [IO.Compression.ZipFile]::ExtractToDirectory($archivePath, $temporary)
        if (-not (Test-CompleteRelease $temporary)) {
            throw 'Extracted release failed package verification'
        }
        Move-Item -LiteralPath $temporary -Destination $destination
        $temporary = $null
        Write-Host "verified-new-release version=$($release.version) path=$destination"
    } finally {
        if ($temporary -and (Test-Path -LiteralPath $temporary)) {
            Remove-Item -LiteralPath $temporary -Recurse -Force
        }
    }
}

if ($ExtractOnly) {
    [pscustomobject]@{
        status = 'PASS'
        version = $release.version
        releaseDirectory = $destination
        archiveSha256 = $actualHash
    } | ConvertTo-Json -Compress
    exit 0
}

if (-not $EnvironmentPath) { throw '-EnvironmentPath is required unless -ExtractOnly is used' }
$environment = Resolve-File $EnvironmentPath 'environment file'
$deployScript = Join-Path $destination 'Deploy-Monitoring.ps1'
$childArgs = @(
    '-NoLogo', '-NoProfile', '-ExecutionPolicy', 'Bypass',
    '-File', $deployScript,
    '-Action', $Action,
    '-EnvironmentPath', $environment,
    '-SecretsPath', $SecretsPath,
    '-NodeName', $NodeName,
    '-InstallRoot', $InstallRoot,
    '-VerifyTimeoutSeconds', [string]$VerifyTimeoutSeconds
)
if ($ReportRoot) { $childArgs += @('-ReportRoot', $ReportRoot) }
if ($Roles -and @($Roles).Count -gt 0) { $childArgs += @('-Roles', ($Roles -join ',')) }
if ($PlanOnly) { $childArgs += '-PlanOnly' }
if ($RequireHealthyCenter) { $childArgs += '-RequireHealthyCenter' }

$powerShellPath = (Get-Process -Id $PID).Path
if (-not $powerShellPath) { $powerShellPath = Join-Path $PSHOME 'powershell.exe' }
$output = @(& $powerShellPath @childArgs 2>&1)
$exitCode = $LASTEXITCODE
$output | ForEach-Object { Write-Host ([string]$_) }
exit $exitCode
