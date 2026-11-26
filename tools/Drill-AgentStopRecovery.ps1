<#
.SYNOPSIS
Controlled Agent outage drill: stop the monitoring Agent, hold, then always restore it.

.DESCRIPTION
Used on the test SP2019 WFE to prove that data-health degrades when the Agent
heartbeat stops and recovers after the service is restarted. The finally block
always attempts a restart, even if the hold window throws.
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [int]$StopSeconds = 360,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-agent-stop.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

Set-Content -LiteralPath $LogPath -Value ("# agent stop/recovery drill " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { W ("!!! service not found: " + $ServiceName); exit 1 }
if ($svc.Status -ne 'Running') {
    W ("service is " + $svc.Status + "; starting before drill")
    Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 5
}
$before = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
W ("before status=" + (Get-Service -Name $ServiceName).Status + " pid=" + $before.ProcessId)

$stoppedAt = Get-Date
try {
    Stop-Service -Name $ServiceName -Force -ErrorAction Stop
    W ("stopped at " + $stoppedAt.ToString('o') + "; hold " + $StopSeconds + "s")
    Start-Sleep -Seconds $StopSeconds
}
finally {
    $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    W ("before restore status=" + $(if ($s) { $s.Status } else { 'NotFound' }))
    Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
        if ($s -and $s.Status -eq 'Running') { break }
    }
    $after = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
    W ("restored status=" + (Get-Service -Name $ServiceName).Status + " pid=" + $after.ProcessId)
}
W 'drill-agent-stop-done'
