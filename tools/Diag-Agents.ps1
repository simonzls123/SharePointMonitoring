<#
.SYNOPSIS
Agent 侧真实状态体检：服务、进程、安装目录、配置、日志尾巴、spool、计划任务、事件日志。

.DESCRIPTION
用于回答一个生产问题：“agent 到底还在不在跑、为什么停了”。
只读，不修改任何东西；结果写到 C:\SharePointMonitoring\tools\diag-agents.log。
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agents.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# agent 体检 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8 } catch { }

W "== 机器 =="
W ("主机名: {0}  时间: {1}  时区: {2}" -f $env:COMPUTERNAME, (Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz'), (Get-TimeZone).Id)

W ""
W "== 相关 Windows 服务 =="
$svc = Get-Service | Where-Object { $_.Name -match 'Monitoring|Archive|SqlCollector|Agent|DocPreview|SharePointMonitoring' -or $_.DisplayName -match 'Monitoring|Archive|SqlCollector|Agent|DocPreview' }
foreach ($s in $svc) {
    $wmi = Get-CimInstance Win32_Service -Filter ("Name='{0}'" -f $s.Name) -ErrorAction SilentlyContinue
    W ("{0,-34} {1,-9} {2,-12} 启动={3,-9} 进程={4,-6} 退出码={5}" -f $s.Name, $s.Status, $s.StartType, $wmi.StartMode, $wmi.ProcessId, $wmi.ExitCode)
    if ($wmi.PathName) { W ("    binPath: " + $wmi.PathName) }
}
if (-not $svc) { W "（没有匹配到任何服务）" }

W ""
W "== 相关进程 =="
Get-Process | Where-Object { $_.ProcessName -match 'Monitoring|Archive|SqlCollector|Agent|DocPreview' } |
    Select-Object Id, ProcessName, StartTime, @{ n = 'WS_MB'; e = { [math]::Round($_.WorkingSet64 / 1MB, 1) } }, @{ n = 'CPU_s'; e = { [math]::Round($_.CPU, 1) } } |
    Format-Table -AutoSize | Out-String -Width 250 | ForEach-Object { W $_ }

W ""
W "== 安装目录（找 exe / dll / 配置） =="
foreach ($d in @('C:\SharePointMonitoring', 'C:\Program Files\SharePointMonitoring', 'C:\Agents', 'C:\ArchiveAgent')) {
    if (-not (Test-Path -LiteralPath $d)) { continue }
    W ("--- {0} ---" -f $d)
    Get-ChildItem -LiteralPath $d -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        $exe = Get-ChildItem -LiteralPath $_.FullName -Filter *.exe -File -ErrorAction SilentlyContinue | Select-Object -First 3
        $cfg = Get-ChildItem -LiteralPath $_.FullName -Filter appsettings*.json -File -ErrorAction SilentlyContinue | Select-Object -First 3
        W ("  {0}  (最后写入 {1})" -f $_.Name, $_.LastWriteTime)
        foreach ($e in $exe) { W ("      exe: {0}  ({1:yyyy-MM-dd HH:mm})" -f $e.Name, $e.LastWriteTime) }
        foreach ($c in $cfg) { W ("      cfg: {0}" -f $c.Name) }
    }
}

W ""
W "== agent 配置文件内容 =="
$cfgCandidates = @()
foreach ($d in @('C:\SharePointMonitoring')) {
    if (Test-Path -LiteralPath $d) {
        $cfgCandidates += Get-ChildItem -LiteralPath $d -Recurse -Filter appsettings.json -File -Depth 3 -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match 'Agent|Collector' }
    }
}
foreach ($c in $cfgCandidates) {
    W ("--- {0} (最后写入 {1:yyyy-MM-dd HH:mm}) ---" -f $c.FullName, $c.LastWriteTime)
    W ((Get-Content -LiteralPath $c.FullName -Raw -Encoding UTF8))
}

W ""
W "== 日志文件（最近写入的 15 个） =="
$logs = @()
foreach ($d in @('C:\SharePointMonitoring', 'C:\ProgramData\SharePointMonitoring')) {
    if (Test-Path -LiteralPath $d) {
        $logs += Get-ChildItem -LiteralPath $d -Recurse -Include *.log, *.jsonl, *.txt -File -Depth 4 -ErrorAction SilentlyContinue |
            Where-Object { $_.Length -gt 0 -and $_.FullName -notmatch '\\bin\\|\\obj\\|tools\\(diag|accept|e2e|_canary)' }
    }
}
foreach ($l in ($logs | Sort-Object LastWriteTime -Descending | Select-Object -First 15)) {
    W ("--- {0}  最后写入 {1:yyyy-MM-dd HH:mm}  大小 {2} 字节 ---" -f $l.FullName, $l.LastWriteTime, $l.Length)
    Get-Content -LiteralPath $l.FullName -Tail 15 -Encoding UTF8 -ErrorAction SilentlyContinue | ForEach-Object { W ("    " + $_) }
}

W ""
W "== spool / 状态目录 =="
foreach ($d in @('C:\ProgramData\SharePointMonitoring', 'C:\SharePointMonitoring\spool', 'C:\SharePointMonitoring\state')) {
    if (Test-Path -LiteralPath $d) {
        $files = Get-ChildItem -LiteralPath $d -Recurse -File -ErrorAction SilentlyContinue
        W ("{0}: {1} 个文件, 共 {2:N0} 字节, 最新 {3}" -f $d, $files.Count, (($files | Measure-Object Length -Sum).Sum), ($files | Sort-Object LastWriteTime -Descending | Select-Object -First 1).LastWriteTime)
    }
}

W ""
W "== 计划任务 =="
Get-ScheduledTask -ErrorAction SilentlyContinue |
    Where-Object { $_.TaskName -match 'Monitor|Archive|Agent|Collector|Sql|SOM' } |
    ForEach-Object {
        $info = $_ | Get-ScheduledTaskInfo -ErrorAction SilentlyContinue
        W ("{0,-40} 状态={1,-10} 上次运行={2} 结果={3} 下次={4}" -f $_.TaskName, $_.State, $info.LastRunTime, $info.LastTaskResult, $info.NextRunTime)
    }

W ""
W "== 应用事件日志（近 2 天，Warning/Error，与 agent 相关） =="
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2, 3; StartTime = (Get-Date).AddDays(-2) } -MaxEvents 200 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'Monitoring|Archive|Agent|\.NET|SqlCollector' -or $_.Message -match 'Monitoring\.Agent|Archive\.Agent|SqlCollector' } |
        Select-Object -First 40 |
        ForEach-Object { W ("[{0:MM-dd HH:mm}] {1} {2}: {3}" -f $_.TimeCreated, $_.LevelDisplayName, $_.ProviderName, (($_.Message -split "`n")[0])) }
} catch { W ("事件日志读取失败: " + $_.Exception.Message) }

W ""
W "== 网卡/连通性（中心 API） =="
# 中心健康检查端点是 /health（没有 /api/health，误报 404 会让人以为中心挂了）。
foreach ($u in @('http://127.0.0.1:5000/health', 'http://192.0.2.3:5000/health')) {
    try {
        $r = Invoke-WebRequest $u -UseBasicParsing -TimeoutSec 10
        W ("{0} -> {1} {2}" -f $u, $r.StatusCode, (($r.Content -replace "`r?`n", ' ')))
    } catch {
        W ("{0} 直连结果: {1}" -f $u, $_.Exception.Message)
    }
}

W ""
W "done"
