<#
.SYNOPSIS
服务中心启动失败：手工启动并抓取事件日志/退出码，定位失败原因。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Api',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-svcstart.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
W ("服务 {0} 状态={1}" -f $ServiceName, $svc.Status)
if ($svc.Status -ne 'Running') {
    W "尝试启动 …"
    try { Start-Service -Name $ServiceName -ErrorAction Stop; W "Start-Service 返回成功" }
    catch { W ("Start-Service 异常：" + $_.Exception.Message) }
    Start-Sleep -Seconds 8
    W ("启动后状态={0}" -f (Get-Service -Name $ServiceName).Status)
}
W "=== 最近应用程序事件（错误/警告）==="
Get-EventLog -LogName Application -Newest 60 -ErrorAction SilentlyContinue |
    Where-Object { $_.EntryType -in @('Error', 'Warning') } |
    Select-Object -First 12 |
    ForEach-Object { W ("[{0}] {1} :: {2}" -f $_.TimeGenerated, $_.Source, (($_.Message -split "`r?`n")[0..2] -join ' | ')) }
W "=== .NET Runtime / 服务控制管理器 ==="
Get-EventLog -LogName System -Newest 40 -ErrorAction SilentlyContinue |
    Where-Object { $_.Source -match 'Service Control Manager|.NET Runtime' } |
    Select-Object -First 8 |
    ForEach-Object { W ("[{0}] {1} :: {2}" -f $_.TimeGenerated, $_.Source, (($_.Message -split "`r?`n")[0..2] -join ' | ')) }
W "diag-svcstart-done"
