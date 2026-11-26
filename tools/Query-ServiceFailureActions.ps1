<#
.SYNOPSIS
检查各 Agent 服务的 SCM 失败动作（进程崩溃后会不会自己起来）——生产必备属性。

.DESCRIPTION
服务被"正常停止"和"进程崩溃"是两回事：崩溃后能否自愈取决于 `sc failure` 的配置
（reset/actions=restart/延迟）。归档 Agent 安装脚本设了 restart/60000，
其它 Agent 是别的脚本装的，可能没设 —— 那就意味着"崩了就一直是停的"，直到人工发现。
本脚本只读，打印每个服务的失败动作 + 当前状态/启动方式。
#>
[CmdletBinding()]
param(
    [string[]]$Services = @('SharePointMonitoring.Agent', 'SharePointMonitoring.SqlCollector', 'SharePointArchiveAgent', 'SharePointMonitoring.Worker', 'DocPreview'),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\service-failure-actions.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 服务失败动作 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

foreach ($n in $Services) {
    $svc = Get-Service -Name $n -ErrorAction SilentlyContinue
    if (-not $svc) { W ("=== {0}  <不存在>" -f $n); continue }
    $q = Get-CimInstance Win32_Service -Filter ("Name='" + $n + "'") -ErrorAction SilentlyContinue
    W ("=== {0}  状态={1} 启动={2} StartName={3} PID={4}" -f $n, $svc.Status, $svc.StartType, $q.StartName, $q.ProcessId)
    $out = & sc.exe qfailure $n 2>&1
    foreach ($line in $out) { W ("    " + $line.Trim()) }
    W ""
}
W "query-service-failure-actions-done"
