<#
.SYNOPSIS
停止 E2E 演练遗留的 Agent 进程与计划任务（清理现场，便于重跑）。
#>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\stop-e2e.log')
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
foreach ($p in (Get-CimInstance Win32_Process -Filter "Name='Archive.Agent.exe'" -ErrorAction SilentlyContinue)) {
    $cl = $p.CommandLine
    if ($cl -match 'e2e-agent' -or $cl -match 'bigsite-agent' -or $cl -match 'deep-agent' -or $cl -match 'AgentSom\\archiveagent') {
        W ("停止 PID={0}：{1}" -f $p.ProcessId, $cl)
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    } else { W ("保留 PID={0}：{1}" -f $p.ProcessId, $cl) }
}
foreach ($p in (Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue)) {
    if ($p.CommandLine -match 'E2E-RealRound\.ps1' -or $p.CommandLine -match 'E2E-BigSite\.ps1' -or $p.CommandLine -match 'E2E-DeepR2\.ps1') {
        W ("停止演练编排进程 PID={0}" -f $p.ProcessId)
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
}
foreach ($t in @('ArchiveRemoteRun')) {
    $out = & schtasks /delete /tn $t /f 2>&1
    W ("schtasks delete {0} => {1}" -f $t, ($out -join ' '))
}
foreach ($t in @('E2E-BigSite', 'E2E-RealRound', 'E2E-DeepR2', 'E2E-DeepR3', 'E2E-DeepR4', 'E2E-Access')) {
    $out = & schtasks /delete /tn $t /f 2>&1
    W ("schtasks delete {0} => {1}" -f $t, ($out -join ' '))
}
# 清理各轮演练专用任务（E2E-Run-R1..R9）
foreach ($t in (Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -like 'E2E-Run-R*' })) {
    $out = & schtasks /delete /tn $t.TaskName /f 2>&1
    W ("schtasks delete {0} => {1}" -f $t.TaskName, ($out -join ' '))
}
W 'stop-e2e-done'
