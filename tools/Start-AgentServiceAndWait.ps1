<#
.SYNOPSIS
启动指定 Agent 服务并等待到 Running（含失败取证）。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [int]$WaitSeconds = 90,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\start-agent-service.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 启动服务 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " " + $ServiceName) -Encoding UTF8
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { W "服务不存在"; W "start-agent-service-done"; exit 1 }
W ("启动前状态: " + $svc.Status)
try { Start-Service -Name $ServiceName -ErrorAction Stop; W "已发出启动" } catch { W ("启动调用失败: " + $_.Exception.GetBaseException().Message) }
$deadline = (Get-Date).AddSeconds($WaitSeconds)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($s.Status -eq 'Running') { W ("已 Running（等待 {0}s 内）" -f [int]((Get-Date) - ($deadline.AddSeconds(-$WaitSeconds))).TotalSeconds); break }
}
$s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
W ("最终状态={0} PID={1} ExitCode={2}" -f $s.Status, $q.ProcessId, $q.ExitCode)
if ($s.Status -ne 'Running') {
    W "最近事件："
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-10) } -MaxEvents 200 -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match [regex]::Escape($ServiceName) -or $_.ProviderName -match 'Monitoring' } |
        Select-Object -First 6 | ForEach-Object { W ("  [{0:HH:mm:ss}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n")[0])) }
}
W "start-agent-service-done"
