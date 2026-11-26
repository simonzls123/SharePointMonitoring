[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$ReleaseRoot = (Join-Path (Split-Path -Parent $PSScriptRoot) 'release')
)

$ErrorActionPreference = 'Stop'
$releaseRoot = (Resolve-Path -LiteralPath $ReleaseRoot).Path.TrimEnd('\')
$keep = @(
    '2026.10.22-final.zip',
    '2026.10.22-final.zip.sha256',
    '2026.10.22-final-install.ps1',
    'SharePointMonitoring-Manual-EXAMPLE.10.22-final.zip',
    'SharePointMonitoring-Manual-EXAMPLE.10.22-final.zip.sha256'
)
$targets = @(Get-ChildItem -LiteralPath $releaseRoot -Force |
    Where-Object { $keep -notcontains $_.Name })

foreach ($item in $targets) {
    $full = [IO.Path]::GetFullPath($item.FullName)
    if ((Split-Path -Parent $full).TrimEnd('\') -ne $releaseRoot) {
        throw "Unsafe cleanup target: $full"
    }
    if ($PSCmdlet.ShouldProcess($full, 'Remove superseded release artifact')) {
        if ($item.PSIsContainer) {
            Remove-Item -LiteralPath $full -Recurse -Force
        } else {
            Remove-Item -LiteralPath $full -Force
        }
    }
}

[pscustomobject]@{
    status = if ($WhatIfPreference) { 'WHATIF' } else { 'PASS' }
    releaseRoot = $releaseRoot
    removed = $targets.Count
    kept = $keep
} | ConvertTo-Json -Depth 4
