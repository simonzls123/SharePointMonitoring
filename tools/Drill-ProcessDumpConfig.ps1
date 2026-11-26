<#
.SYNOPSIS
Temporarily enable or restore the Agent automatic process-dump option for a bounded drill.

.DESCRIPTION
The script discovers the installed Agent release from the Windows service ImagePath,
backs up appsettings.json once, changes only CaptureProcessDumpOnAnomaly, and restarts
the service. It never prints configuration values or credentials.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Enable', 'Restore')]
    [string]$Action,
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-process-dump-config.log'
)

$ErrorActionPreference = 'Stop'
function W([string]$message) {
    Write-Host $message
    try { Add-Content -LiteralPath $LogPath -Value $message -Encoding UTF8 } catch { }
}

Set-Content -LiteralPath $LogPath -Value (
    "# process dump config drill " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') +
    " host=" + $env:COMPUTERNAME + " action=" + $Action
) -Encoding UTF8

$service = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
if (-not $service -or -not $service.PathName) { throw "找不到服务 $ServiceName" }

$match = [regex]::Match($service.PathName, '"([^"]*Monitoring\.Agent\.dll)"')
if (-not $match.Success) { throw "无法从服务 ImagePath 识别 Monitoring.Agent.dll" }
$releaseDir = Split-Path -Parent $match.Groups[1].Value
$configPath = Join-Path $releaseDir 'appsettings.json'
$backupPath = $configPath + '.before-dump-drill'
if (-not (Test-Path -LiteralPath $configPath)) { throw "配置文件不存在：$configPath" }

if ($Action -eq 'Enable') {
    if (-not (Test-Path -LiteralPath $backupPath)) {
        Copy-Item -LiteralPath $configPath -Destination $backupPath -Force
    }
    $json = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if (-not $json.Agent) { throw '配置缺少 Agent 节点' }
    $json.Agent | Add-Member -NotePropertyName CaptureProcessDumpOnAnomaly `
        -NotePropertyValue $true -Force
    if (-not $json.Agent.ProcessDumpDirectory) {
        $json.Agent | Add-Member -NotePropertyName ProcessDumpDirectory `
            -NotePropertyValue 'C:\ProgramData\SharePointMonitoring\Agent\dumps' -Force
    }
    $json | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $configPath -Encoding UTF8
} else {
    if (-not (Test-Path -LiteralPath $backupPath)) {
        throw "找不到备份：$backupPath"
    }
    Copy-Item -LiteralPath $backupPath -Destination $configPath -Force
    Remove-Item -LiteralPath $backupPath -Force
}

Restart-Service -Name $ServiceName -Force
$deadline = (Get-Date).AddSeconds(90)
do {
    Start-Sleep -Seconds 2
    $service = Get-Service -Name $ServiceName
} while ($service.Status -ne 'Running' -and (Get-Date) -lt $deadline)
if ($service.Status -ne 'Running') { throw "服务未恢复 Running：$($service.Status)" }

$effective = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
W ("release={0}" -f $releaseDir)
W ("captureOnAnomaly={0}" -f [bool]$effective.Agent.CaptureProcessDumpOnAnomaly)
W ("service={0}" -f $service.Status)
W 'process-dump-config-drill-done'
