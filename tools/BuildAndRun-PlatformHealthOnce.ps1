<#
.SYNOPSIS
Build the SOM Access.Collector and run one read-only platform-health collection.

.DESCRIPTION
Uses the already deployed accesscollector.config.json (and its Agent Token) without
rewriting it. The build is written to a separate staging directory; the installed
Access.Collector is not replaced by this script.
#>
[CmdletBinding()]
param(
    [string]$Project = 'C:\SharePointMonitoring\_src\src\Access.Collector\Access.Collector.csproj',
    [string]$ConfigPath = 'C:\SharePointMonitoring\AccessCollector\accesscollector.config.json',
    [string]$StageRoot = 'C:\SharePointMonitoring\_build',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\platform-health-once.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

Set-Content -LiteralPath $LogPath -Value ("# platform health once " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
if (-not (Test-Path -LiteralPath $ConfigPath)) { W ("!!! config not found: " + $ConfigPath); exit 1 }
if (-not (Test-Path -LiteralPath $Project)) { W ("!!! project not found: " + $Project); exit 1 }

$stage = Join-Path $StageRoot ("access-collector-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null
W ("publish -> " + $stage)
& dotnet publish $Project -c Release -o $stage -p:EnableSharePointSom=true --nologo -v m 2>&1 |
    ForEach-Object { W ("  " + $_) }
if ($LASTEXITCODE -ne 0) { W ("!!! publish failed: " + $LASTEXITCODE); exit 1 }

$exe = Join-Path $stage 'Access.Collector.exe'
if (-not (Test-Path -LiteralPath $exe)) { W ("!!! missing " + $exe); exit 1 }
W "run: --console --platform-health"
& $exe --config $ConfigPath --console --platform-health 2>&1 | ForEach-Object { W ("  " + $_) }
W ("exit=" + $LASTEXITCODE)
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
W 'platform-health-once-done'
