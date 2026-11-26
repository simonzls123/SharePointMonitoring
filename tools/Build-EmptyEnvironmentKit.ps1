<#
.SYNOPSIS
Builds the distributable empty-environment kit from the signed r26 ZIP.

.DESCRIPTION
The five role binaries and their manifests come from a frozen one-click ZIP.
This script adds deployment documentation, examples, prerequisite scripts,
the Microsoft .NET 10 Hosting Bundle and a new outer hash sidecar.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BaseArchive,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$')][string]$KitVersion,
    [Parameter(Mandatory)][string]$RuntimeInstallerPath,
    [Parameter(Mandatory)][string]$RuntimeSha256,
    [string]$OutputParent,
    [string]$WorkRoot
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'MonitoringRelease.Common.ps1')

$repo = Split-Path -Parent $PSScriptRoot
if (-not $OutputParent) { $OutputParent = Join-Path $repo 'release' }
if (-not $WorkRoot) { $WorkRoot = Join-Path $repo 'out\empty-environment-kit' }

$baseArchivePath = (Resolve-Path -LiteralPath $BaseArchive).ProviderPath
$baseSidecar = $baseArchivePath + '.sha256'
if (-not (Test-Path -LiteralPath $baseSidecar -PathType Leaf)) {
    throw "Base archive checksum is missing: $baseSidecar"
}
$baseHash = (Get-FileHash -LiteralPath $baseArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
$expectedBaseHash = ((Get-Content -LiteralPath $baseSidecar -Raw).Trim() -split '\s+')[0].ToLowerInvariant()
if ($baseHash -ne $expectedBaseHash) {
    throw "Base archive hash mismatch. Expected $expectedBaseHash, actual $baseHash"
}

$runtimePath = (Resolve-Path -LiteralPath $RuntimeInstallerPath).ProviderPath
$runtimeHash = (Get-FileHash -LiteralPath $runtimePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($runtimeHash -ine $RuntimeSha256) {
    throw "Runtime installer hash mismatch. Expected $RuntimeSha256, actual $runtimeHash"
}

$work = Resolve-MonitoringChildPath $WorkRoot $KitVersion
$output = Resolve-MonitoringChildPath $OutputParent $KitVersion
$archivePath = Join-Path $OutputParent ($KitVersion + '.zip')
if (Test-Path -LiteralPath $work) { throw "Kit work directory already exists: $work" }
if (Test-Path -LiteralPath $output) { throw "Kit output directory already exists: $output" }
if (Test-Path -LiteralPath $archivePath) { throw "Kit archive already exists: $archivePath" }

New-Item -ItemType Directory -Path $WorkRoot, $OutputParent -Force | Out-Null
$expanded = Expand-MonitoringReleaseArchive -ArchivePath $baseArchivePath -DestinationPath $work
$baseRelease = $expanded.release
foreach ($role in @($baseRelease.roles)) {
    $null = Test-MonitoringPackage -PackageDir (Join-Path $work $role) `
        -ExpectedVersion $baseRelease.version
}

$deliveryDocs = Join-Path $repo 'docs\空环境部署包-2026.10.22'
$docsDestination = Join-Path $work 'docs'
New-Item -ItemType Directory -Path $docsDestination -Force | Out-Null
Get-ChildItem -LiteralPath $deliveryDocs -Filter '*.md' -File |
    Where-Object Name -ne 'README-先看这里.md' |
    Copy-Item -Destination $docsDestination

Copy-Item -LiteralPath (Join-Path $deliveryDocs 'README-先看这里.md') `
    -Destination (Join-Path $work 'README-先看这里.md')
Copy-Item -LiteralPath (Join-Path $deliveryDocs 'README-先看这里.md') `
    -Destination (Join-Path $work 'README-FRESH-INSTALL.md') -Force
Copy-Item -LiteralPath (Join-Path $repo 'deploy\environment.input.example.json') `
    -Destination (Join-Path $work 'environment.input.example.json') -Force
Copy-Item -LiteralPath (Join-Path $repo 'deploy\environment.input.filled-example.json') `
    -Destination (Join-Path $work 'environment.input.filled-example.json')
Copy-Item -LiteralPath (Join-Path $repo 'deploy\environment.input.two-node-example.json') `
    -Destination (Join-Path $work 'environment.input.two-node-example.json')
Copy-Item -LiteralPath (Join-Path $repo 'deploy\deployment-secrets.example.json') `
    -Destination (Join-Path $work 'deployment-secrets.example.json') -Force

$toolsDestination = Join-Path $work 'tools'
foreach ($name in @(
    'Test-MonitoringPrerequisites.ps1',
    'Initialize-MonitoringDatabase.ps1',
    'Install-MonitoringRuntimePrerequisites.ps1',
    'Disable-MonitoringCenterAutoMigrate.ps1',
    'Initialize-MonitoringSecrets.ps1',
    'Test-MonitoringConfiguration.ps1'
)) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) `
        -Destination (Join-Path $toolsDestination $name) -Force
}

$prerequisites = Join-Path $work 'prerequisites'
New-Item -ItemType Directory -Path $prerequisites -Force | Out-Null
$runtimeName = Split-Path -Leaf $runtimePath
Copy-Item -LiteralPath $runtimePath -Destination (Join-Path $prerequisites $runtimeName)
Set-Content -LiteralPath (Join-Path $prerequisites ($runtimeName + '.sha256')) `
    -Value ($runtimeHash + '  ' + $runtimeName) -Encoding ASCII

$metadata = [ordered]@{
    kitVersion = $KitVersion
    builtUtc = [DateTime]::UtcNow.ToString('o')
    applicationVersion = [string]$baseRelease.version
    schemaVersion = [int]$baseRelease.schemaVersion
    baseArchive = Split-Path -Leaf $baseArchivePath
    baseArchiveSha256 = $baseHash
    runtimeInstaller = $runtimeName
    runtimeInstallerSha256 = $runtimeHash
    roles = @($baseRelease.roles)
    environmentConfigurationIncluded = $false
}
$metadata | ConvertTo-Json -Depth 8 |
    Set-Content -LiteralPath (Join-Path $work 'KIT-METADATA.json') -Encoding UTF8

New-Item -ItemType Directory -Path $output -Force | Out-Null
foreach ($item in Get-ChildItem -LiteralPath $work -Force) {
    Copy-Item -LiteralPath $item.FullName -Destination $output -Recurse
}
foreach ($role in @($baseRelease.roles)) {
    $null = Test-MonitoringPackage -PackageDir (Join-Path $output $role) `
        -ExpectedVersion $baseRelease.version
}
Convert-MonitoringPowerShellScriptsToUtf8Bom -Root $output

$created = New-MonitoringReleaseArchive -ReleaseDir $output -ArchivePath $archivePath
$bootstrap = Join-Path $OutputParent ($KitVersion + '-install.ps1')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-MonitoringPackage.ps1') `
    -Destination $bootstrap
$bootstrapText = [IO.File]::ReadAllText($bootstrap, (New-Object Text.UTF8Encoding($false, $true)))
[IO.File]::WriteAllText($bootstrap, $bootstrapText, (New-Object Text.UTF8Encoding($true)))

[pscustomobject]@{
    status = 'PASS'
    kitVersion = $KitVersion
    applicationVersion = $baseRelease.version
    releaseDirectory = $output
    archive = $created.path
    archiveSha256 = $created.sha256
    sidecar = $created.sidecar
    bootstrap = $bootstrap
    runtimeSha256 = $runtimeHash
} | ConvertTo-Json -Depth 6
exit 0
