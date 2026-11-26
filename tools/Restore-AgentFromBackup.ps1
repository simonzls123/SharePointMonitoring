<#
.SYNOPSIS
把 Agent 安装目录整体回滚到指定备份目录并起服务（保证采集不中断）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$BackupDir,
    [string]$InstallDir = 'C:\SharePointMonitoring\Agent',
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\restore-agent-backup.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 回滚 Agent " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
if (-not (Test-Path -LiteralPath $BackupDir)) { W ("!!! 备份目录不存在 " + $BackupDir); W "restore-agent-backup-done"; exit 1 }
$cfgKeep = Join-Path $env:TEMP ("agent-cfg-" + [guid]::NewGuid().ToString('N') + ".json")
if (Test-Path -LiteralPath (Join-Path $InstallDir 'appsettings.json')) { Copy-Item -LiteralPath (Join-Path $InstallDir 'appsettings.json') -Destination $cfgKeep -Force }

Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
$failed = "$InstallDir.failed-$ts"
try {
    Move-Item -LiteralPath $InstallDir -Destination $failed -Force -ErrorAction Stop
    W ("当前目录已移到 " + $failed)
} catch { W ("移动失败: " + $_.Exception.Message) }
Copy-Item -LiteralPath $BackupDir -Destination $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
W ("已从备份恢复: " + $BackupDir)
if (Test-Path -LiteralPath $cfgKeep) { Copy-Item -LiteralPath $cfgKeep -Destination (Join-Path $InstallDir 'appsettings.json') -Force; W "现场配置已还原" }
Start-Service -Name $ServiceName -ErrorAction SilentlyContinue
Start-Sleep -Seconds 12
$s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$q = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
W ("服务状态={0} PID={1}" -f $s.Status, $q.ProcessId)
W ("恢复的 dll 写入时间: " + (Get-Item -LiteralPath (Join-Path $InstallDir 'Monitoring.Agent.dll') -ErrorAction SilentlyContinue).LastWriteTime)
W "restore-agent-backup-done"
