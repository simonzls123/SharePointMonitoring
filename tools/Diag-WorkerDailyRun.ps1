<#
.SYNOPSIS
核对 Worker 的日任务是否正常跑完（含新加的"内容库每日快照"），以及是否有任务失败告警。
#>
[CmdletBinding()]
param(
    [int]$Minutes = 30,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-worker-daily.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# Worker 日任务核对 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$q = Get-CimInstance Win32_Service -Filter "Name='SharePointMonitoring.Worker'" -ErrorAction SilentlyContinue
W ("Worker 服务：State={0} PID={1} StartMode={2} StartName={3}" -f $q.State, $q.ProcessId, $q.StartMode, $q.StartName)
W ("Worker 进程启动时间：" + (Get-Process -Id $q.ProcessId -ErrorAction SilentlyContinue).StartTime)

W ""
W ("== 近 {0} 分钟相关事件（日任务/快照/失败）==" -f $Minutes)
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = (Get-Date).AddMinutes(-$Minutes) } -MaxEvents 400 -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match '日任务|内容库每日快照|执行失败|SchedulerService|候选扫描' } |
        Select-Object -First 12 |
        ForEach-Object { W ("[{0:HH:mm:ss}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, ((($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -First 2) -join ' / ')) }
} catch { W ("读取失败: " + $_.Exception.Message) }

W ""
W "== 失败类事件（Level 1/2） =="
try {
    $errs = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2; StartTime = (Get-Date).AddMinutes(-$Minutes) } -MaxEvents 200 -ErrorAction SilentlyContinue
    W ("共 {0} 条" -f @($errs).Count)
    $errs | Select-Object -First 5 | ForEach-Object { W ("  [{0:HH:mm:ss}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n")[0])) }
} catch { }
W "diag-worker-daily-done"
