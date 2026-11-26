<#
.SYNOPSIS
打印最近一条 .NET Runtime（1023/1026）事件的完整消息 —— 定位 apphost/dotnet 启动失败的具体原因。
#>
[CmdletBinding()]
param(
    [int]$Minutes = 30,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-last-dotnet-error.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 最近 .NET Runtime 错误 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
$since = (Get-Date).AddMinutes(-$Minutes)
try {
    $ev = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = '.NET Runtime'; StartTime = $since } -MaxEvents 20 -ErrorAction SilentlyContinue
    W ("共 {0} 条" -f @($ev).Count)
    foreach ($e in ($ev | Sort-Object TimeCreated -Descending | Select-Object -First 3)) {
        W ("=== [{0:HH:mm:ss}] id={1}" -f $e.TimeCreated, $e.Id)
        $e.Message -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -First 20 | ForEach-Object { W ("  " + $_.Trim()) }
    }
} catch { W ("读取失败: " + $_.Exception.Message) }

W ""
W "== 服务当前 binPath =="
foreach ($n in @('SharePointMonitoring.Agent')) {
    $q = Get-CimInstance Win32_Service -Filter ("Name='" + $n + "'") -ErrorAction SilentlyContinue
    if ($q) { W ("  {0}: {1}" -f $n, $q.PathName) }
}
W "diag-last-dotnet-error-done"
