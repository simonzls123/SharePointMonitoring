<#
.SYNOPSIS
立即触发 Worker 的"日任务"（内容库快照 → 增长预测 → 站点风险评分 → 基线 → 保留期清理 → 日报）。

.DESCRIPTION
Worker 在**启动时**会跑一次日任务（SchedulerService 第 49 行"启动日任务"），
所以想立刻见效（例如刚补齐了农场盘点数据，要让容量风险/站点风险评分立刻有值），
重启 Worker 服务即可，不用等到每天的定时点。

本脚本：重启服务 → 轮询 Worker 日志里的"日任务完成" → 打印关键日志行。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Worker',
    [int]$WaitSeconds = 300,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\trigger-worker-daily.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# trigger worker daily " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { W ('!!! 找不到服务 ' + $ServiceName); W 'trigger-worker-daily-done'; return }
W ('重启前：' + $svc.Name + ' ' + $svc.Status)

$logFile = $null
foreach ($p in @('C:\SharePointMonitoring\Worker\worker.log', 'C:\SharePointMonitoring\Worker\logs\worker.log')) {
    if (Test-Path -LiteralPath $p) { $logFile = $p; break }
}
if (-not $logFile) {
    $cand = Get-ChildItem 'C:\SharePointMonitoring\Worker' -Recurse -File -Include *.log -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($cand) { $logFile = $cand.FullName }
}
W ('Worker 日志文件：' + $(if ($logFile) { $logFile } else { '（未找到）' }))

$before = if ($logFile) { (Get-Item -LiteralPath $logFile).Length } else { 0 }
Restart-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 5
W ('重启后：' + (Get-Service -Name $ServiceName).Status)

if ($logFile) {
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 10
        try {
            $fs = [System.IO.File]::Open($logFile, 'Open', 'Read', 'ReadWrite')
            $fs.Seek($before, 'Begin') | Out-Null
            $sr = New-Object System.IO.StreamReader($fs)
            $text = $sr.ReadToEnd()
            $sr.Close(); $fs.Close()
        } catch { $text = '' }
        if ($text -match '日任务完成') {
            W '== 日任务输出 =='
            foreach ($line in ($text -split "`r?`n" | Where-Object { $_ -match '内容库每日快照|日任务完成|评分|预测|站点风险|清理|失败' } | Select-Object -Last 25)) { W ('  ' + $line) }
            break
        }
    }
}
W 'trigger-worker-daily-done'
