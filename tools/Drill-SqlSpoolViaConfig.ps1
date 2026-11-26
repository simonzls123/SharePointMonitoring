<#
.SYNOPSIS
演练：监控 Agent 写不进监控库时，是否落 spool、恢复后是否自动补传（不丢数据）。

.DESCRIPTION
上一版用防火墙阻断 1433 没生效（现场机器防火墙未启用，见日志），所以改用**配置级**故障注入：
  1) 备份 Agent 的 appsettings.json；
  2) 把 SqlConnectionString 的端口临时改成 1444（=连不上的库）→ 重启服务；
  3) 等 SpoolSeconds：取证 spool 文件数 + 事件日志里"暂不可写/进入本地 spool"；
  4) **无论成败都还原配置并重启**（finally 保证）；
  5) 等 RecoverSeconds：取证 spool 是否排空、写入是否恢复。

只动 C:\SharePointMonitoring\Agent\appsettings.json，不动中心。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Drill-SqlSpoolViaConfig.ps1 -LogFile C:\SharePointMonitoring\tools\drill-sql-spool.log -LogDoneMarker drill-sql-spool-done
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\SharePointMonitoring\Agent\appsettings.json',
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    # 注意：Agent 的可靠队列叫 queue（不是 spool）—— 现场第一次演练就是因为查错目录，
    # 把"队列在正常工作"误判成"没有落盘"。
    [string]$SpoolDir = 'C:\ProgramData\SharePointMonitoring\Agent\queue',
    [string]$QuarantineDir = 'C:\ProgramData\SharePointMonitoring\Agent\quarantine',
    [int]$SpoolSeconds = 75,
    [int]$RecoverSeconds = 120,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-sql-spool.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# spool 补传演练(配置注入) " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

W "== 0. 环境事实（解释上版演练为什么没生效）=="
try {
    Get-NetFirewallProfile -ErrorAction Stop | ForEach-Object { W ("  防火墙 profile {0}: Enabled={1}" -f $_.Name, $_.Enabled) }
    W ("  MpsSvc 服务: " + (Get-Service MpsSvc -ErrorAction SilentlyContinue).Status)
} catch { W ("  读取防火墙状态失败: " + $_.Exception.Message) }

function Spool([string]$tag) {
    if (-not (Test-Path -LiteralPath $SpoolDir)) { W ("  [{0}] spool 目录不存在" -f $tag); return }
    $root = @(Get-ChildItem -LiteralPath $SpoolDir -File -ErrorAction SilentlyContinue)
    $sub = @(Get-ChildItem -LiteralPath $SpoolDir -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.DirectoryName -ne $SpoolDir })
    W ("  [{0}] spool 队列 {1} 个；隔离/阻塞 {2} 个" -f $tag, $root.Count, $sub.Count)
    if ($root.Count -gt 0) {
        $oldest = $root | Sort-Object LastWriteTime | Select-Object -First 1
        W ("      最旧: {0}  {1}" -f $oldest.LastWriteTime, $oldest.Name)
    }
}
function DbFreshness([string]$tag) {
    try {
        Add-Type -AssemblyName System.Data
        $cs = 'Server=192.0.2.6;Database=SharePointMonitoring;Integrated Security=True;TrustServerCertificate=True;Encrypt=False;Connect Timeout=8'
        $cn = New-Object System.Data.SqlClient.SqlConnection $cs
        $cn.Open()
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = "SELECT TOP 3 received_at, record_count FROM ingest_batch WHERE agent_id = 'WIN-0HCOS5TO4J1' ORDER BY received_at DESC"
        $cmd.CommandTimeout = 30
        $rd = $cmd.ExecuteReader()
        $rows = @()
        while ($rd.Read()) { $rows += ("{0:HH:mm:ss} ({1} 条)" -f ([datetime]$rd.GetValue(0)).ToLocalTime(), $rd.GetValue(1)) }
        $rd.Close(); $cn.Close()
        W ("  [{0}] 最近入库批次: {1}" -f $tag, ($rows -join ' | '))
    } catch { W ("  [{0}] 查库失败: {1}" -f $tag, $_.Exception.Message) }
}
function Events([string]$tag) {
    try {
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2, 3; StartTime = (Get-Date).AddMinutes(-6) } -MaxEvents 400 -ErrorAction SilentlyContinue |
            Where-Object { $_.ProviderName -match 'Monitoring' } |
            Select-Object -First 8 |
            ForEach-Object { W ("  [{0}] {1:HH:mm:ss} {2}" -f $tag, $_.TimeCreated, (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Skip 2 -First 1)) }
    } catch { }
}
function Restart-Agent { Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 12 }

if (-not (Test-Path -LiteralPath $ConfigPath)) { throw "找不到配置文件 $ConfigPath" }
$backup = "$ConfigPath.drill-bak"
Copy-Item -LiteralPath $ConfigPath -Destination $backup -Force
Spool 'before'
DbFreshness 'before'

try {
    W ""
    W "== 1. 注入故障：SqlConnectionString 端口改 1444 =="
    $raw = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8
    $broken = $raw -replace 'Server=([^;]+);', 'Server=$1,1444;'
    if ($broken -eq $raw) { W "  !!! 连接串里没有 Server=，改用 Database=SharePointMonitoring 主机名替换" ; $broken = $raw -replace '(Server=)([^,;]+)', '$1$2,1444' }
    Set-Content -LiteralPath $ConfigPath -Value $broken -Encoding UTF8
    $check = (Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | Select-String -Pattern 'Server=[^;"]*' -AllMatches).Matches | Select-Object -First 1
    W ("  现在的连接串片段: " + $check.Value)
    Restart-Agent
    W ("  服务状态: " + (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)

    Start-Sleep -Seconds $SpoolSeconds
    W ""
    W ("== 2. 故障注入 {0}s 后 ==" -f $SpoolSeconds)
    Spool 'during'
    if (Test-Path -LiteralPath $QuarantineDir) {
        $q = @(Get-ChildItem -LiteralPath $QuarantineDir -File -ErrorAction SilentlyContinue)
        W ("  [during] quarantine {0} 个文件" -f $q.Count)
    }
    DbFreshness 'during'
    Events 'during'
} finally {
    W ""
    W "== 3. 还原配置并重启（finally 保证执行）=="
    try {
        Copy-Item -LiteralPath $backup -Destination $ConfigPath -Force
        $ok = ((Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8) -notmatch ',1444')
        W ("  配置已还原: {0}" -f $ok)
        Restart-Agent
        W ("  服务状态: " + (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue).Status)
    } catch { W ("  还原失败(需人工检查!): " + $_.Exception.Message) }
}

W ""
W ("== 4. 恢复 {0}s 后 ==" -f $RecoverSeconds)
Start-Sleep -Seconds $RecoverSeconds
Spool 'after'
DbFreshness 'after'
Events 'after'
W "drill-sql-spool-done"
