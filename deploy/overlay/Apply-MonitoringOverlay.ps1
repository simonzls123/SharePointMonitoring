[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'Low')]
param(
    [Parameter(Mandatory)][string]$TargetRelease,
    [switch]$PlanOnly
)

$ErrorActionPreference = 'Stop'

$manifestPath = Join-Path $PSScriptRoot 'overlay-manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "Overlay manifest is missing: $manifestPath"
}
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json

if (-not (Test-Path -LiteralPath $TargetRelease -PathType Container)) {
    throw "Target release directory does not exist: $TargetRelease"
}
$targetRoot = (Resolve-Path -LiteralPath $TargetRelease).ProviderPath.TrimEnd('\', '/')
$releasePath = Join-Path $targetRoot 'release.json'
if (-not (Test-Path -LiteralPath $releasePath -PathType Leaf)) {
    throw "Target is not an extracted monitoring release: $targetRoot"
}
$release = Get-Content -LiteralPath $releasePath -Raw | ConvertFrom-Json
if ([string]$release.version -ne [string]$manifest.targetApplicationVersion) {
    throw "Overlay targets $($manifest.targetApplicationVersion), but the selected release is $($release.version)"
}

$payloadRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'payload')).TrimEnd('\', '/')
$changes = New-Object System.Collections.Generic.List[object]
$addCount = 0
$updateCount = 0
$currentCount = 0
foreach ($entry in @($manifest.files)) {
    $relative = [string]$entry.path
    if ([string]::IsNullOrWhiteSpace($relative) -or
        [IO.Path]::IsPathRooted($relative) -or
        $relative -match '(^|[\\/])\.\.([\\/]|$)') {
        throw "Invalid overlay path: $relative"
    }

    $source = [IO.Path]::GetFullPath((Join-Path $payloadRoot $relative))
    if (-not $source.StartsWith($payloadRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Overlay path escapes the payload directory: $relative"
    }
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
        throw "Overlay payload file is missing: $relative"
    }
    $sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($sourceHash -ne ([string]$entry.sha256).ToLowerInvariant()) {
        throw "Overlay payload hash mismatch: $relative"
    }

    $destination = [IO.Path]::GetFullPath((Join-Path $targetRoot $relative))
    if (-not $destination.StartsWith($targetRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Overlay destination escapes the release directory: $relative"
    }
    $action = if (-not (Test-Path -LiteralPath $destination -PathType Leaf)) {
        'Add'
    } elseif ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant() -eq $sourceHash) {
        'Current'
    } else {
        'Update'
    }
    switch ($action) {
        'Add' { $addCount++ }
        'Update' { $updateCount++ }
        'Current' { $currentCount++ }
    }
    $changes.Add([pscustomobject]@{
        action = $action
        path = $relative
        source = $source
        destination = $destination
    })
}

if ($PlanOnly) {
    [pscustomobject]@{
        status = 'PLAN_READY'
        target = $targetRoot
        overlayVersion = [string]$manifest.overlayVersion
        add = $addCount
        update = $updateCount
        current = $currentCount
        files = $changes.ToArray()
    } | ConvertTo-Json -Depth 5
    exit 0
}

if ($currentCount -eq $changes.Count) {
    [pscustomobject]@{ status = 'ALREADY_CURRENT'; target = $targetRoot } | ConvertTo-Json
    exit 0
}
if (-not $PSCmdlet.ShouldProcess($targetRoot, "Apply $($addCount + $updateCount) deployment documentation overlay files")) {
    exit 0
}
foreach ($change in $changes) {
    if ($change.action -eq 'Current') { continue }
    $parent = Split-Path -Parent $change.destination
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    Copy-Item -LiteralPath $change.source -Destination $change.destination -Force
}

[pscustomobject]@{
    status = 'APPLIED'
    target = $targetRoot
    overlayVersion = [string]$manifest.overlayVersion
    added = $addCount
    updated = $updateCount
} | ConvertTo-Json
exit 0
