<#
.SYNOPSIS
取证：本机上次启动时间、关键服务状态/启动方式、以及最近的开关机事件（用于重启生存测试）。
#>
[CmdletBinding()]
param(
    [string[]]$Services = @('SharePointMonitoring.Agent', 'SharePointArchiveAgent', 'SharePointMonitoring.SqlCollector', 'W3SVC', 'SPTimerV4', 'SPAdminV4', 'SPWriterV4', 'SharePoint Port 80'),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-boot-services.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 启动时间与服务状态 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
$os = Get-CimInstance Win32_OperatingSystem
W ("上次启动: {0}   已运行: {1:N1} 小时" -f $os.LastBootUpTime, ((Get-Date) - $os.LastBootUpTime).TotalHours)
W ("当前时间: " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
W ""
W "== 关键服务 =="
foreach ($n in $Services) {
    $s = Get-Service -Name $n -ErrorAction SilentlyContinue
    if (-not $s) { W ("  {0,-34} <不存在>" -f $n); continue }
    $q = Get-CimInstance Win32_Service -Filter ("Name='" + $n + "'") -ErrorAction SilentlyContinue
    W ("  {0,-34} {1,-8} {2,-10} PID={3,-6} StartName={4}" -f $s.Name, $s.Status, $s.StartType, $q.ProcessId, $q.StartName)
}
W ""
W "== 最近的开关机/服务控制事件（System 日志，近 30 分钟）=="
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; StartTime = (Get-Date).AddMinutes(-30) } -MaxEvents 400 -ErrorAction SilentlyContinue |
        Where-Object { $_.Id -in @(6005, 6006, 6008, 1074, 7036, 7000, 7009, 7031) } |
        Sort-Object TimeCreated -Descending | Select-Object -First 15 |
        ForEach-Object { W ("  [{0:HH:mm:ss}] id={1} {2}" -f $_.TimeCreated, $_.Id, (($_.Message -split "`r?`n")[0])) }
} catch { W ("  读取失败: " + $_.Exception.Message) }
W "diag-boot-services-done"
