<#
.SYNOPSIS
取服务启动失败时的系统侧证据（.NET Runtime / Application Error / SCM 7031/7034/7000/7009）。
#>
[CmdletBinding()]
param(
    [int]$Minutes = 25,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-service-start-failure.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 服务启动失败取证 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
$since = (Get-Date).AddMinutes(-$Minutes)

W ("== Application 日志（最近 {0} 分钟，Error/Warning，全部 provider）==" -f $Minutes)
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2, 3; StartTime = $since } -MaxEvents 200 -ErrorAction SilentlyContinue |
        Sort-Object TimeCreated -Descending |
        Select-Object -First 25 |
        ForEach-Object {
            W ("[{0:HH:mm:ss}] {1} id={2}" -f $_.TimeCreated, $_.ProviderName, $_.Id)
            (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -First 4) | ForEach-Object { W ("    " + $_.Trim()) }
        }
} catch { W ("  读取失败: " + $_.Exception.Message) }

W ""
W "== System 日志里的 Service Control Manager（最近 window）=="
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = $since } -MaxEvents 60 -ErrorAction SilentlyContinue |
        Sort-Object TimeCreated -Descending | Select-Object -First 20 |
        ForEach-Object { W ("[{0:HH:mm:ss}] id={1} {2}" -f $_.TimeCreated, $_.Id, (($_.Message -split "`r?`n")[0])) }
} catch { W ("  读取失败: " + $_.Exception.Message) }

W ""
W "== 事件日志里 .NET Runtime / Application Error 明细 =="
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since } -MaxEvents 300 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match '\.NET Runtime|Application Error|Windows Error Reporting' } |
        Select-Object -First 8 |
        ForEach-Object { W ("[{0:HH:mm:ss}] {1}" -f $_.TimeCreated, $_.ProviderName); W ("    " + (($_.Message -replace "`r?`n", ' ').Substring(0, [Math]::Min(400, $_.Message.Length)))) }
} catch { }
W "diag-service-start-failure-done"
