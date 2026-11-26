<#
.SYNOPSIS
把"独立访问采集组件"注册成计划任务（每 N 分钟跑一轮 --console --once），并立即跑一次验证。

.DESCRIPTION
Access.Collector 支持 Windows 服务与 console 两种运行方式。本环境用计划任务：
  优势 = 不用注册服务、不涉及服务账号/密码落盘、每轮独立进程（出错不会长期挂着），日志可追溯。
  生产若要常驻服务，用 sc create（注意 PowerShell 下 sc 的引号坑，或用注册表 ImagePath）。

校验：注册后 `schtasks /query /tn` 看触发器，`schtasks /run` 立即跑一轮，再看日志时间戳是否刷新。
#>
[CmdletBinding()]
param(
    [string]$TaskName = 'AccessCollector',
    [string]$Exe = 'C:\SharePointMonitoring\AccessCollector\Access.Collector.exe',
    [int]$EveryMinutes = 15,
    [string]$RunAsUser = 'CONTOSO\svc-monitoring',
    [Parameter(Mandatory = $true)][string]$RunAsPassword,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\install-access-collector-task.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 安装访问采集计划任务 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

if (-not (Test-Path -LiteralPath $Exe)) { W ("!!! 缺少 " + $Exe); exit 1 }
$tr = '"{0}" --console --once' -f $Exe
W ("任务行为: " + $tr)
$out = & schtasks.exe /create /tn $TaskName /tr $tr /sc minute /mo $EveryMinutes /ru $RunAsUser /rp $RunAsPassword /f 2>&1
W ("schtasks /create -> " + ($out -join ' '))
Start-Sleep -Seconds 2

W ""
W "== 回读任务 =="
& schtasks.exe /query /tn $TaskName /fo LIST /v 2>&1 | Select-String -Pattern '任务名|TaskName|要运行的任务|Task To Run|状态|Status|下次运行时间|Next Run Time|运行方式|Run As User|上次运行时间|Last Run Time|上次结果|Last Result' | ForEach-Object { W ("  " + $_.Line.Trim()) }

W ""
W "== 立即跑一轮 =="
$log = 'C:\ProgramData\AccessCollector\iis-cursors.json'
$before = if (Test-Path -LiteralPath $log) { (Get-Item -LiteralPath $log).LastWriteTime } else { [datetime]::MinValue }
& schtasks.exe /run /tn $TaskName 2>&1 | ForEach-Object { W ("  schtasks /run -> " + $_) }
for ($i = 0; $i -lt 24; $i++) {
    Start-Sleep -Seconds 5
    if ((Test-Path -LiteralPath $log) -and (Get-Item -LiteralPath $log).LastWriteTime -gt $before) { W ("  游标已刷新（" + (Get-Item -LiteralPath $log).LastWriteTime + "）"); break }
}
W ("  游标文件最后写入: " + (Get-Item -LiteralPath $log -ErrorAction SilentlyContinue).LastWriteTime)
W "install-access-collector-task-done"

