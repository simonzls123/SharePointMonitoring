<#
.SYNOPSIS
强制停止中心服务（Api/Worker）并确认进程退出——部署时若"停服务"超时会留下半新半旧目录。
#>
[CmdletBinding()]
param(
    [string[]]$Services = @('SharePointMonitoring.Api', 'SharePointMonitoring.Worker'),
    [int]$WaitSeconds = 120,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\force-stop-center.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
foreach ($name in $Services) {
    $svc = Get-CimInstance Win32_Service -Filter "Name='$name'" -ErrorAction SilentlyContinue
    if (-not $svc) { W "$name 不存在"; continue }
    W ("{0} 状态={1} PID={2}" -f $name, $svc.State, $svc.ProcessId)
    if ($svc.State -ne 'Stopped') {
        Stop-Service -Name $name -Force -ErrorAction Continue
        $deadline = (Get-Date).AddSeconds($WaitSeconds)
        while ((Get-Date) -lt $deadline) {
            $s = Get-CimInstance Win32_Service -Filter "Name='$name'" -ErrorAction SilentlyContinue
            if ($s.State -eq 'Stopped') { break }
            Start-Sleep -Seconds 3
        }
        $s = Get-CimInstance Win32_Service -Filter "Name='$name'" -ErrorAction SilentlyContinue
        W ("停服务后：状态={0} PID={1}" -f $s.State, $s.ProcessId)
        if ($s.State -ne 'Stopped' -and $s.ProcessId -gt 0) {
            W ("强制结束 PID={0}" -f $s.ProcessId)
            Stop-Process -Id $s.ProcessId -Force -ErrorAction Continue
            Start-Sleep -Seconds 3
        }
        W ("最终：{0}" -f (Get-Service -Name $name -ErrorAction SilentlyContinue).Status)
    }
}
W 'force-stop-center-done'
