<#
.SYNOPSIS
打印 Worker 最近的错误事件全文（定位"日任务 执行失败"这类问题的异常栈）。
#>
[CmdletBinding()]
param(
    [int]$Minutes = 40,
    [int]$Top = 4,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-worker-errors.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# Worker 错误全文 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
try {
    $ev = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Monitoring.Worker'; Level = 1, 2; StartTime = (Get-Date).AddMinutes(-$Minutes) } -MaxEvents 40 -ErrorAction SilentlyContinue
    W ("共 {0} 条" -f @($ev).Count)
    foreach ($e in ($ev | Sort-Object TimeCreated -Descending | Select-Object -First $Top)) {
        W ("=== [{0:HH:mm:ss}] level={1}" -f $e.TimeCreated, $e.LevelDisplayName)
        $e.Message -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 60 | ForEach-Object { W ("  " + $_.Trim()) }
    }
} catch { W ("读取失败: " + $_.Exception.Message) }
W "diag-worker-errors-done"
