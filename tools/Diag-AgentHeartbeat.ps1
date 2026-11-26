<#
.SYNOPSIS
定位“agent 在跑但心跳失败”：完整事件告警文本 + 从本机实测中心地址 + spool/状态目录。

.DESCRIPTION
只读。输出 C:\SharePointMonitoring\tools\diag-agent-heartbeat.log。
#>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-heartbeat.log')

$ErrorActionPreference = 'Continue'
function W([string]$m) { try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 心跳诊断 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

W "== Agent 服务进程与命令行 =="
$svc = Get-CimInstance Win32_Service -Filter "Name='SharePointMonitoring.Agent'"
W ("状态={0} PID={1} 启动={2}" -f $svc.State, $svc.ProcessId, $svc.PathName)
if ($svc.ProcessId) {
    $p = Get-Process -Id $svc.ProcessId -ErrorAction SilentlyContinue
    if ($p) { W ("  进程 {0} 启动时间={1} 线程={2} 内存={3} MB" -f $p.ProcessName, $p.StartTime, $p.Threads.Count, [math]::Round($p.WorkingSet64 / 1MB, 1)) }
}

W ""
W "== 本机 agent 的中心地址解析/连通性 =="
foreach ($u in @('http://WIN-0HCOS5TO4J1:5000/api/health', 'http://192.0.2.3:5000/api/health', 'http://localhost:5000/api/health')) {
    try {
        $r = Invoke-WebRequest $u -UseBasicParsing -TimeoutSec 10
        W ("{0} -> HTTP {1} : {2}" -f $u, $r.StatusCode, ($r.Content -replace '\s+', ' ').Substring(0, [Math]::Min(80, $r.Content.Length)))
    } catch {
        W ("{0} -> 失败: {1}" -f $u, $_.Exception.Message)
    }
}
W "-- DNS 解析 --"
try { [System.Net.Dns]::GetHostAddresses('WIN-0HCOS5TO4J1') | ForEach-Object { W ("  WIN-0HCOS5TO4J1 => " + $_.IPAddressToString) } } catch { W ("  DNS 失败: " + $_.Exception.Message) }

W ""
W "== 事件日志：SharePointMonitoring.Agent 最近 6 条完整内容 =="
try {
    $evts = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'SharePointMonitoring.Agent' } -MaxEvents 6 -ErrorAction SilentlyContinue
    foreach ($e in $evts) {
        W ("--- {0:yyyy-MM-dd HH:mm:ss} [{1}] id={2} ---" -f $e.TimeCreated, $e.LevelDisplayName, $e.Id)
        W $e.Message
    }
    if (-not $evts) { W "（无记录）" }
} catch { W ("读取失败: " + $_.Exception.Message) }

W ""
W "== 其他服务的事件日志（Worker / SqlCollector / DocPreview） =="
foreach ($prov in @('SharePointMonitoring.Worker', 'SharePointMonitoring.SqlCollector', 'DocPreview')) {
    $evts = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $prov } -MaxEvents 3 -ErrorAction SilentlyContinue
    if ($evts) {
        foreach ($e in $evts) { W ("[{0}][{1:MM-dd HH:mm}] {2}: {3}" -f $prov, $e.TimeCreated, $e.LevelDisplayName, (($e.Message -split "`r?`n")[0])) }
    } else { W ("[{0}] 无事件日志" -f $prov) }
}

W ""
W "== agent 状态/spool 目录 =="
foreach ($d in @('C:\ProgramData\SharePointMonitoring', 'C:\SharePointMonitoring\Agent\state', 'C:\SharePointMonitoring\Agent\spool', 'C:\SharePointMonitoring\spool')) {
    if (Test-Path -LiteralPath $d) {
        $f = Get-ChildItem -LiteralPath $d -Recurse -File -ErrorAction SilentlyContinue
        W ("{0}: {1} 文件 / {2:N0} 字节（最新 {3}）" -f $d, $f.Count, (($f | Measure-Object Length -Sum).Sum), ($f | Sort-Object LastWriteTime -Descending | Select-Object -First 1).LastWriteTime)
        $f | Sort-Object LastWriteTime -Descending | Select-Object -First 5 | ForEach-Object { W ("    " + $_.FullName + "  " + $_.LastWriteTime) }
    } else { W ("{0}: 不存在" -f $d) }
}

W ""
W "== Archive.Agent 是否作为服务/任务在跑 =="
$archSvc = Get-CimInstance Win32_Service | Where-Object { $_.PathName -match 'Archive.Agent' }
if ($archSvc) { $archSvc | ForEach-Object { W ("服务 {0} 状态={1} 命令={2}" -f $_.Name, $_.State, $_.PathName) } } else { W "没有任何 Windows 服务在跑 Archive.Agent.exe" }
$archProc = Get-Process -Name 'Archive.Agent' -ErrorAction SilentlyContinue
if ($archProc) { $archProc | ForEach-Object { W ("进程 Archive.Agent PID={0} 启动={1}" -f $_.Id, $_.StartTime) } } else { W "没有 Archive.Agent 进程" }
Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match 'Archive|Som|Agent' } | ForEach-Object {
    $i = $_ | Get-ScheduledTaskInfo -ErrorAction SilentlyContinue
    W ("任务 {0} 状态={1} 上次={2} 结果={3}" -f $_.TaskName, $_.State, $i.LastRunTime, $i.LastTaskResult)
}

W ""
W "== DocPreview 服务状态与配置 =="
$dp = Get-CimInstance Win32_Service -Filter "Name='DocPreview'"
if ($dp) { W ("状态={0} 启动={1} 命令={2}" -f $dp.State, $dp.StartMode, $dp.PathName) }
$dpLog = 'C:\WebApps\DocPreview\logs'
if (Test-Path $dpLog) {
    $last = Get-ChildItem $dpLog -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($last) { W ("DocPreview 日志 {0} 最后写入 {1:yyyy-MM-dd HH:mm}" -f $last.Name, $last.LastWriteTime); foreach ($l in (Get-Content $last.FullName -Tail 10 -ErrorAction SilentlyContinue)) { W ("    " + $l) } }
} else { W "DocPreview 日志目录不存在: $dpLog" }
try { $r = Invoke-WebRequest 'http://192.0.2.3:8080/health' -UseBasicParsing -TimeoutSec 8; W ("DocPreview /health -> {0} {1}" -f $r.StatusCode, ($r.Content -replace '\s+',' ')) } catch { W ("DocPreview /health -> 失败: " + $_.Exception.Message) }

W "done"
