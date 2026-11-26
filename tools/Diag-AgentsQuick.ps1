<#
.SYNOPSIS
Agent 快速体检（只读、轻量）：服务 / 进程 / 安装目录 / 最近日志 / spool。

.DESCRIPTION
只做本地检查（不需要 SharePoint 农场权限），因此可以用 WMI 进程直接跑，
不受"WMI 进程无网络凭据"限制。输出 C:\SharePointMonitoring\tools\diag-agents.log。
#>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agents.log')

$ErrorActionPreference = 'Continue'
function W([string]$m) { try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }

Set-Content -LiteralPath $LogPath -Value ("# agent 快速体检 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
W ("主机 {0} / 时间 {1} / 时区 {2}" -f $env:COMPUTERNAME, (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), (Get-TimeZone).Id)

W ""
W "== 服务 =="
foreach ($s in (Get-Service | Where-Object { $_.Name -match 'Monitoring|Archive|SqlCollector|Agent|DocPreview' -or $_.DisplayName -match 'Monitoring|Archive|SqlCollector|Agent|DocPreview' })) {
    $c = Get-CimInstance Win32_Service -Filter ("Name='{0}'" -f $s.Name) -ErrorAction SilentlyContinue
    W ("{0,-32} {1,-9} {2,-10} 启动={3,-9} PID={4,-6} 退出码={5}" -f $s.Name, $s.Status, $s.StartType, $c.StartMode, $c.ProcessId, $c.ExitCode)
    if ($c.PathName) { W ("     " + $c.PathName) }
}

W ""
W "== 进程 =="
foreach ($p in (Get-Process | Where-Object { $_.ProcessName -match 'Monitoring|Archive|SqlCollector|Agent|DocPreview' })) {
    W ("{0,-22} PID={1,-6} 启动={2} 内存={3} MB CPU={4}s" -f $p.ProcessName, $p.Id, $p.StartTime, [math]::Round($p.WorkingSet64 / 1MB, 1), [math]::Round($p.CPU, 1))
}

W ""
W "== C:\SharePointMonitoring 一级结构 =="
foreach ($d in (Get-ChildItem 'C:\SharePointMonitoring' -Directory -ErrorAction SilentlyContinue)) {
    $exes = @(Get-ChildItem -LiteralPath $d.FullName -Filter *.exe -File -ErrorAction SilentlyContinue)
    W ("  {0,-26} 最后写入={1:yyyy-MM-dd HH:mm}  子目录={2}  exe={3}" -f $d.Name, $d.LastWriteTime, @(Get-ChildItem -LiteralPath $d.FullName -Directory -ErrorAction SilentlyContinue).Count, ($exes | Select-Object -First 4 | ForEach-Object { $_.Name }) -join ',')
}

W ""
W "== agent 相关目录里的 exe / 配置（最多 3 层） =="
foreach ($f in (Get-ChildItem 'C:\SharePointMonitoring' -Recurse -Depth 3 -Include *.exe, appsettings*.json -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\obj\\|\\node_modules\\' })) {
    W ("  {0,-95} {1:yyyy-MM-dd HH:mm} {2} 字节" -f $f.FullName, $f.LastWriteTime, $f.Length)
}

W ""
W "== 最近写入的日志（含末尾 12 行） =="
$logs = Get-ChildItem 'C:\SharePointMonitoring' -Recurse -Depth 3 -Include *.log, *.jsonl -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Length -gt 0 -and $_.FullName -notmatch '\\obj\\' } |
    Sort-Object LastWriteTime -Descending | Select-Object -First 8
foreach ($l in $logs) {
    W ("--- {0}  最后写入 {1:yyyy-MM-dd HH:mm}  {2} 字节 ---" -f $l.FullName, $l.LastWriteTime, $l.Length)
    foreach ($line in (Get-Content -LiteralPath $l.FullName -Tail 12 -Encoding UTF8 -ErrorAction SilentlyContinue)) { W ("    " + $line) }
}

W ""
W "== 计划任务（agent 相关） =="
foreach ($t in (Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match 'Monitor|Archive|Agent|Collector|Sql' })) {
    $i = $t | Get-ScheduledTaskInfo -ErrorAction SilentlyContinue
    W ("{0,-34} {1,-10} 上次={2} 结果={3}" -f $t.TaskName, $t.State, $i.LastRunTime, $i.LastTaskResult)
}

W ""
W "== 事件日志（近 2 天，来源/消息含 Agent，最多 25 条） =="
try {
    foreach ($e in (Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddDays(-2) } -MaxEvents 400 -ErrorAction SilentlyContinue |
            Where-Object { $_.ProviderName -match 'Monitoring|Archive|Agent|\.NET Runtime' -or $_.Message -match 'Monitoring\.Agent|Archive\.Agent|SqlCollector' } |
            Select-Object -First 25)) {
        W ("[{0:MM-dd HH:mm}] {1} {2}: {3}" -f $e.TimeCreated, $e.LevelDisplayName, $e.ProviderName, (($e.Message -split "`r?`n")[0]))
    }
} catch { W ("事件日志: " + $_.Exception.Message) }

W "done"
