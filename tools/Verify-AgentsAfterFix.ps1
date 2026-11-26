<#
.SYNOPSIS
三个 Agent 修复后的效果核验（服务状态 / 事件日志告警是否停 / spool 是否清空 / 数据是否在流）。

.DESCRIPTION
回答四件事，全部要证据：
  1) 服务是否 Running，启动方式是否 Automatic（能扛重启）；
  2) 事件日志里 2601 与"保存游标失败"是否还在出现（按时间统计最近 60 分钟）；
  3) SqlCollector spool 是否仍积压；
  4) 归档 Agent FastScan 是否恢复到"站点=N 行>0"。
只读。
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\verify-agents-after-fix.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# verify agents after fix " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

W "== 1. 服务状态 =="
foreach ($n in @('SharePointMonitoring.Agent', 'SharePointMonitoring.SqlCollector', 'SharePointArchiveAgent', 'SharePointMonitoring.Worker', 'DocPreview', 'W3SVC')) {
    $s = Get-Service -Name $n -ErrorAction SilentlyContinue
    if (-not $s) { W ("{0,-34} <不存在>" -f $n); continue }
    $q = Get-CimInstance Win32_Service -Filter ("Name='" + $n + "'") -ErrorAction SilentlyContinue
    W ("{0,-34} {1,-8} {2,-10} PID={3,-6} StartName={4}" -f $n, $s.Status, $s.StartType, $q.ProcessId, $q.StartName)
}

W ""
W "== 2. 事件日志告警（最近 90 分钟，按 provider + 关键内容分组）=="
try {
    $cut = (Get-Date).AddMinutes(-90)
    $ev = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2, 3; StartTime = $cut } -MaxEvents 1500 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'Monitoring|Archive|SqlCollector' }
    W ("  近 90 分钟 agent 相关告警共 {0} 条" -f @($ev).Count)
    $ev | Group-Object { ($_.ProviderName) + ' | ' + (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Skip 2 -First 1) } |
        Sort-Object Count -Descending | Select-Object -First 8 | ForEach-Object { W ("    x{0,5}  {1}" -f $_.Count, $_.Name) }
    $since2601 = @($ev | Where-Object { $_.Message -match '2601|2627' })
    W ("  其中 2601/2627（唯一键冲突）: {0} 条" -f $since2601.Count)
    if ($since2601.Count -gt 0) {
        W ("    最近一条时间: " + ($since2601 | Sort-Object TimeCreated -Descending | Select-Object -First 1).TimeCreated)
    }
    $sinceCursor = @($ev | Where-Object { $_.Message -match '保存游标' })
    W ("  其中 '保存游标失败': {0} 条" -f $sinceCursor.Count)
    if ($sinceCursor.Count -gt 0) {
        W ("    最近一条时间: " + ($sinceCursor | Sort-Object TimeCreated -Descending | Select-Object -First 1).TimeCreated)
    }
} catch { W ("  事件日志读取失败: " + $_.Exception.Message) }

W ""
W "== 3. spool 积压 =="
foreach ($d in @('C:\ProgramData\SharePointMonitoring\SqlCollector\spool', 'C:\ProgramData\SharePointMonitoring\Agent\spool')) {
    if (-not (Test-Path -LiteralPath $d)) { W ("{0}: <无目录>" -f $d); continue }
    $root = @(Get-ChildItem -LiteralPath $d -File -ErrorAction SilentlyContinue)
    $sub = @(Get-ChildItem -LiteralPath $d -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.DirectoryName -ne $d })
    W ("{0}: 队列 {1} 个文件，子目录(隔离/阻塞) {2} 个文件" -f $d, $root.Count, $sub.Count)
    if ($root.Count -gt 0) {
        $oldest = $root | Sort-Object LastWriteTime | Select-Object -First 1
        W ("    最旧: {0}  {1}" -f $oldest.LastWriteTime, $oldest.Name)
    }
}

W ""
W "== 4. 归档 Agent FastScan 最近 5 行 =="
$log = 'C:\SharePointMonitoring\ArchiveAgent\logs\archive-agent.log'
if (Test-Path -LiteralPath $log) {
    Get-Content -LiteralPath $log -Tail 40 -Encoding UTF8 | Where-Object { $_ -match 'FastScan|启动|多网站集' } | Select-Object -Last 5 | ForEach-Object { W ("    " + $_) }
}

W ""
W "== 5. 中心侧 Agent 登记 =="
try {
    $m = Invoke-RestMethod -Uri 'http://127.0.0.1:5000/api/archive/agents/monitor' -Headers @{ 'X-User' = 'verify'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 20
    foreach ($a in $m.agents) {
        W ("    {0} 状态={1} 心跳={2} 站点数={3} -> {4}" -f $a.agentId, $a.status, $a.lastHeartbeat, @($a.sites).Count, (@($a.sites) -join ' ; '))
    }
} catch { W ("    中心回读失败: " + $_.Exception.Message) }

W ""
W "done"
