<#
.DEPRECATED（2026-09-23）
  本脚本在**防火墙未启用**的机器上无效：它用 New-NetFirewallRule 阻断 1433，
  而现场那台服务器三个配置档 Enabled=False → 阻断不生效 → 演练"跑完"却什么都没测，
  还可能得到"没有 spool、疑似丢数据"的错误结论。
  请使用 `tools\Drill-WriteOutageSpool.ps1`（配置级中断 + 7 项断言，已 PASS）。
  保留本文件仅为记录"防火墙未启用"这一现场事实。

.SYNOPSIS
演练：监控库（SQL）中断时，Agent 是否把批次落本地 spool、恢复后是否自动补传（不丢数据）。

.DESCRIPTION
用本机防火墙临时阻断到监控库（192.0.2.6:1433）的出站连接，模拟 SQL 故障/网络闪断：
  1) 记录演练前 spool 文件数；
  2) 阻断 1433（出站）→ 等 100s → 取证：spool 文件数、事件日志里"暂不可写/进入本地 spool"；
  3) **无论成败都立刻移除防火墙规则**（finally 保证，避免把库永久封死）；
  4) 等 100s → 取证：spool 是否排空、事件日志是否恢复；
  5) 结论：演练期间采集到的批次有没有丢（spool 计数 + 补传证据）。

注意：本次演练期间中心 API 也连不上 SQL，属于预期（同时验证中心能否自恢复）。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Drill-SqlOutageSpool.ps1 -LogFile C:\SharePointMonitoring\tools\drill-sql-outage.log -LogDoneMarker drill-sql-outage-done
#>
[CmdletBinding()]
param(
    [string]$SqlHost = '192.0.2.6',
    [int]$OutageSeconds = 100,
    [int]$RecoverSeconds = 120,
    [string]$RuleName = 'SPM-Drill-Block-Sql1433',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-sql-outage.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# SQL 中断补传演练 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$spools = @(
    'C:\ProgramData\SharePointMonitoring\Agent\spool',
    'C:\ProgramData\SharePointMonitoring\SqlCollector\spool'
)
function SpoolCounts([string]$tag) {
    foreach ($d in $spools) {
        if (-not (Test-Path -LiteralPath $d)) { W ("  [{0}] {1}: <无目录>" -f $tag, $d); continue }
        $root = @(Get-ChildItem -LiteralPath $d -File -ErrorAction SilentlyContinue)
        $sub = @(Get-ChildItem -LiteralPath $d -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.DirectoryName -ne $d })
        $bytes = ($root | Measure-Object Length -Sum).Sum
        W ("  [{0}] {1}: 队列 {2} 个 / {3:N0} 字节；隔离+阻塞 {4} 个" -f $tag, $d, $root.Count, $bytes, $sub.Count)
    }
}
function RecentAgentEvents([string]$tag) {
    try {
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2, 3; StartTime = (Get-Date).AddMinutes(-5) } -MaxEvents 400 -ErrorAction SilentlyContinue |
            Where-Object { $_.ProviderName -match 'Monitoring|Archive' } |
            Select-Object -First 8 |
            ForEach-Object { W ("  [{0}] {1:HH:mm:ss} {2}: {3}" -f $tag, $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Skip 2 -First 1)) }
    } catch { W ("  [{0}] 事件日志读取失败: {1}" -f $tag, $_.Exception.Message) }
}

W "== 0. 演练前 =="
SpoolCounts 'before'
W ("  到 {0}:1433 的连通性: {1}" -f $SqlHost, (Test-NetConnection -ComputerName $SqlHost -Port 1433 -WarningAction SilentlyContinue).TcpTestSucceeded)

try {
    W ""
    W ("== 1. 阻断出站 {0}:1433（规则 {1}）==" -f $SqlHost, $RuleName)
    Get-NetFirewallRule -DisplayName $RuleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
    New-NetFirewallRule -DisplayName $RuleName -Direction Outbound -Action Block -Protocol TCP -RemotePort 1433 -RemoteAddress $SqlHost -Profile Any -ErrorAction Stop | Out-Null
    W "  已阻断"

    Start-Sleep -Seconds $OutageSeconds
    W ""
    W ("== 2. 中断 {0}s 后 ==" -f $OutageSeconds)
    W ("  到 {0}:1433 的连通性: {1}（预期 False）" -f $SqlHost, (Test-NetConnection -ComputerName $SqlHost -Port 1433 -WarningAction SilentlyContinue).TcpTestSucceeded)
    SpoolCounts 'during'
    RecentAgentEvents 'during'
} finally {
    W ""
    W "== 3. 移除阻断规则（finally 保证执行）=="
    try {
        Get-NetFirewallRule -DisplayName $RuleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
        $left = Get-NetFirewallRule -DisplayName $RuleName -ErrorAction SilentlyContinue
        W ("  规则已移除: {0}" -f ($null -eq $left))
    } catch { W ("  移除失败(需人工检查!): " + $_.Exception.Message) }
}

Start-Sleep -Seconds 20
W ("  恢复后到 {0}:1433 的连通性: {1}（预期 True）" -f $SqlHost, (Test-NetConnection -ComputerName $SqlHost -Port 1433 -WarningAction SilentlyContinue).TcpTestSucceeded)

W ""
W ("== 4. 恢复 {0}s 后 ==" -f $RecoverSeconds)
Start-Sleep -Seconds $RecoverSeconds
SpoolCounts 'after'
RecentAgentEvents 'after'
try {
    $r = Invoke-WebRequest 'http://127.0.0.1:5000/health' -UseBasicParsing -TimeoutSec 15
    W ("  中心 /health -> {0} {1}" -f $r.StatusCode, $r.Content)
} catch { W ("  中心 /health 失败: " + $_.Exception.Message) }

W "drill-sql-outage-done"
