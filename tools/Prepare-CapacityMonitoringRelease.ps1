<#
.SYNOPSIS
Prepare manifest.json files for the current capacity-monitoring release packages.
#>
[CmdletBinding()]
param(
    [ValidateSet('Center', 'Farm')]
    [string]$Target = 'Center',
    [string]$Version = '2026.10.18.1',
    [string]$SchemaVersion = '67',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\prepare-capacity-release.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# prepare capacity release " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$packages = if ($Target -eq 'Farm') {
    @(
        @{ Dir = 'C:\SharePointMonitoring\_build\agent-20261018-process-final4'; Notes = 'WFE Agent with process forensics' },
        @{ Dir = 'C:\SharePointMonitoring\_build\access-collector-20261018-115834'; Notes = 'FarmInventory platform health' }
    )
} else {
    @(
        @{ Dir = 'C:\SharePointMonitoring\_build\api-20261018-150007'; Notes = 'Capacity monitoring Center API' },
        @{ Dir = 'C:\SharePointMonitoring\_build\worker-20261018-121351'; Notes = 'Capacity monitoring Worker' },
        @{ Dir = 'C:\SharePointMonitoring\_build\agent-20261018-process-final4'; Notes = 'WFE Agent with process forensics' },
        @{ Dir = 'C:\SharePointMonitoring\_build\sqlcollector-20261018-152033'; Notes = 'SQL collector with bounded Top SQL' },
        @{ Dir = 'C:\SharePointMonitoring\_build\web-20261018-153100'; Notes = 'Capacity monitoring Web' }
    )
}

foreach ($package in $packages) {
    if (-not (Test-Path -LiteralPath $package.Dir)) { throw "发布目录不存在：$($package.Dir)" }
    W ("manifest: " + $package.Dir)
    $root = (Resolve-Path -LiteralPath $package.Dir).Path
    $files = Get-ChildItem -LiteralPath $root -File -Recurse |
        Sort-Object FullName |
        ForEach-Object {
            [pscustomobject]@{
                path = $_.FullName.Substring($root.Length).TrimStart('\')
                bytes = $_.Length
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }
    $manifest = [ordered]@{
        packageName = Split-Path -Leaf $root
        version = $Version
        runtime = 'net10.0'
        schemaVersion = $SchemaVersion
        builtUtc = [DateTime]::UtcNow.ToString('o')
        changeNotes = $package.Notes
        fileCount = @($files).Count
        files = @($files | Where-Object { $_.path -ne 'manifest.json' })
    }
    $json = $manifest | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText((Join-Path $root 'manifest.json'), $json, (New-Object System.Text.UTF8Encoding($false)))
    W ("manifest-ok: {0} files={1}" -f $package.Dir, @($files).Count)
}
W 'prepare-capacity-release-done'
