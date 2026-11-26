<#
.SYNOPSIS
临时调整 SQL 采集器的"备份历史"采集节奏（默认每 60 个周期≈1 小时一次），用于快速验证闭环，跑完记得还原。

.DESCRIPTION
为什么需要：`SQL_BACKUP_AGE` 规则的数据源是 `sql_backup_history`，而该模块默认每小时才采一次
（BackupEveryNCycles=60 × IntervalSeconds=60）。做完备份后要等最长一小时才能看到告警收敛，
验证太慢；本脚本把它临时调成每 N 周期采一次（例如 1 = 每 60 秒），验证完再调回 60。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Set-SqlCollectorBackupCadence.ps1 `
  -ScriptArguments '-EveryNCycles 1' -RemoteHost WIN-0HCOS5TO4J1 `
  -LogFile C:\SharePointMonitoring\tools\sqlcollector-cadence.log -LogDoneMarker sqlcollector-cadence-done
#>
[CmdletBinding()]
param(
    [int]$EveryNCycles = 1,
    [string]$ConfigPath = 'C:\SharePointMonitoring\SqlCollector\appsettings.json',
    [string]$ServiceName = 'SharePointMonitoring.SqlCollector',
    [switch]$NoRestart,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sqlcollector-cadence.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# SQL 采集器备份节奏 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
if (-not (Test-Path -LiteralPath $ConfigPath)) { W ('!!! 找不到 ' + $ConfigPath); W 'sqlcollector-cadence-done'; exit 2 }

$bak = "$ConfigPath.cadence-bak"
Copy-Item -LiteralPath $ConfigPath -Destination $bak -Force
W ('配置已备份 -> ' + $bak)

$j = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$old = if ($j.SqlCollector.PSObject.Properties.Name -contains 'BackupEveryNCycles') { $j.SqlCollector.BackupEveryNCycles } else { '(默认 60)' }
if ($j.SqlCollector.PSObject.Properties.Name -contains 'BackupEveryNCycles') { $j.SqlCollector.BackupEveryNCycles = $EveryNCycles }
else { $j.SqlCollector | Add-Member -NotePropertyName BackupEveryNCycles -NotePropertyValue $EveryNCycles }
$j | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
W ("BackupEveryNCycles: {0} -> {1}" -f $old, $EveryNCycles)

if (-not $NoRestart) {
    Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 12
    W ("服务 {0} 状态 = {1}" -f $ServiceName, (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)
}
W 'sqlcollector-cadence-done'
