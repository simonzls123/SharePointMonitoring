<#
.SYNOPSIS
给 Agent 相关服务配置 SCM 失败动作（进程崩溃后自动重启），并打印结果。

.DESCRIPTION
现场实证（2026-09-22，192.0.2.3）：
  归档 Agent  : FAILURE_ACTIONS = 重启动/延迟 60000  → 崩了自己起来
  监控 Agent  : （无）RESET_PERIOD=0                → 崩了就一直停着，直到人工发现/重启机器
  SqlCollector: （无）
  Worker      : （无）
  DocPreview  : （无）
对"要发布到生产"的监控产品来说这是硬伤：服务进程崩溃（未捕获异常、OOM 被 Job Object 杀、被杀毒拦截）
后没人知道。本脚本给这些服务统一设置：重置期 24 小时 + 前三次失败各延迟 60 秒重启。

幂等：重复执行只覆盖同样的配置。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Set-AgentServiceRecovery.ps1 -LogFile C:\SharePointMonitoring\tools\set-service-recovery.log -LogDoneMarker set-service-recovery-done
#>
[CmdletBinding()]
param(
    [string[]]$Services = @('SharePointMonitoring.Agent', 'SharePointMonitoring.SqlCollector', 'SharePointArchiveAgent', 'SharePointMonitoring.Worker', 'DocPreview'),
    [int]$ResetSeconds = 86400,
    [int]$RestartDelayMs = 60000,
    [int]$RestartTimes = 3,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-service-recovery.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 配置服务失败动作 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$actions = (1..$RestartTimes | ForEach-Object { "restart/$RestartDelayMs" }) -join '/'

foreach ($n in $Services) {
    $svc = Get-Service -Name $n -ErrorAction SilentlyContinue
    if (-not $svc) { W ("=== {0}  <不存在，跳过>" -f $n); continue }
    W ("=== {0}  当前状态={1}" -f $n, $svc.Status)
    $before = (& sc.exe qfailure $n 2>&1) -join ' | '
    W ("  设置前: " + (($before -split '\|' | Where-Object { $_ -match 'RESET_PERIOD|FAILURE_ACTIONS|重启动|RESTART' }) -join ' ; '))
    $out = & sc.exe failure $n reset= $ResetSeconds actions= $actions 2>&1
    foreach ($line in $out) { W ("  sc> " + $line.Trim()) }
    Start-Sleep -Seconds 1
    $after = (& sc.exe qfailure $n 2>&1)
    W ("  设置后: " + (($after | Where-Object { $_ -match 'RESET_PERIOD|重启动|RESTART' } | ForEach-Object { $_.Trim() }) -join ' ; '))
    W ""
}

W "== 汇总（每个服务的失败动作）=="
foreach ($n in $Services) {
    if (-not (Get-Service -Name $n -ErrorAction SilentlyContinue)) { continue }
    $lines = (& sc.exe qfailure $n 2>&1) | Where-Object { $_ -match 'RESET_PERIOD|重启动|RESTART_|FAILURE_ACTIONS' } | ForEach-Object { $_.Trim() }
    W ("  {0}: {1}" -f $n, ($lines -join ' ; '))
}
W "set-service-recovery-done"
