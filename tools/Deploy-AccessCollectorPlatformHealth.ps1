<#
.SYNOPSIS
Deploy the SOM Access.Collector build and enable the OM platform-health source.

.DESCRIPTION
Preserves the existing accesscollector.config.json (including its Agent Token),
updates only EnablePlatformHealthSource and the interval, then runs the existing
AccessCollector scheduled task once.
#>
[CmdletBinding()]
param(
    [string]$Project = 'C:\SharePointMonitoring\_src\src\Access.Collector\Access.Collector.csproj',
    [string]$InstallDir = 'C:\SharePointMonitoring\AccessCollector',
    [string]$TaskName = 'AccessCollector',
    [string]$StageRoot = 'C:\SharePointMonitoring\_build',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\deploy-access-platform-health.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

Set-Content -LiteralPath $LogPath -Value ("# deploy access collector platform health " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
$config = Join-Path $InstallDir 'accesscollector.config.json'
if (-not (Test-Path -LiteralPath $config)) { W ("!!! config not found: " + $config); exit 1 }
if (-not (Test-Path -LiteralPath $Project)) { W ("!!! project not found: " + $Project); exit 1 }

$stage = Join-Path $StageRoot ("access-collector-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null
W ("publish -> " + $stage)
& dotnet publish $Project -c Release -o $stage -p:EnableSharePointSom=true --nologo -v m 2>&1 |
    ForEach-Object { W ("  " + $_) }
if ($LASTEXITCODE -ne 0) { W ("!!! publish failed: " + $LASTEXITCODE); exit 1 }

& schtasks.exe /end /tn $TaskName 2>&1 | ForEach-Object { W ("schtasks end: " + $_) }
Start-Sleep -Seconds 2
$backup = $config + '.bak-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
Copy-Item -LiteralPath $config -Destination $backup -Force
W ("config backup: " + $backup)

& robocopy $stage $InstallDir /E /XF accesscollector.config.json /NFL /NDL /NJH /NJS /NP | Out-Null
W ("robocopy exit=" + $LASTEXITCODE)
if ($LASTEXITCODE -ge 8) { W "!!! robocopy failed"; exit 1 }

try {
    $cfg = Get-Content -LiteralPath $config -Raw | ConvertFrom-Json
    $cfg | Add-Member -NotePropertyName EnablePlatformHealthSource -NotePropertyValue $true -Force
    $cfg | Add-Member -NotePropertyName PlatformHealthIntervalSeconds -NotePropertyValue 900 -Force
    $cfg | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $config -Encoding UTF8
    W "config updated: EnablePlatformHealthSource=true; interval=900s"
} catch {
    W ("!!! config update failed: " + $_.Exception.Message)
    Copy-Item -LiteralPath $backup -Destination $config -Force
    exit 1
}

& schtasks.exe /run /tn $TaskName 2>&1 | ForEach-Object { W ("schtasks run: " + $_) }
$collectorLog = 'C:\ProgramData\AccessCollector\access-collector.log'
$deadline = (Get-Date).AddSeconds(120)
$seen = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    if (Test-Path -LiteralPath $collectorLog) {
        $lines = @(Get-Content -LiteralPath $collectorLog -Tail 80 -Encoding UTF8 -ErrorAction SilentlyContinue)
        if ($lines -match '平台健康上报成功|平台健康上报失败') { $seen = $true; break }
    }
}
W ("platform health log seen=" + $seen)
if (Test-Path -LiteralPath $collectorLog) {
    Get-Content -LiteralPath $collectorLog -Tail 25 -Encoding UTF8 | ForEach-Object { W ("  " + $_) }
}
W 'deploy-access-platform-health-done'
