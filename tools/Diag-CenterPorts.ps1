<#
.SYNOPSIS
诊断中心（Monitoring.Api）在农场服务器上的监听端口、进程与启动方式。

.DESCRIPTION
用于确认"管理中心跑的是哪个目录、哪个进程、是不是服务"，便于部署新版中心后重启。
通过 tools/Run-OnSharePoint.ps1 投送到农场服务器执行。
#>
[CmdletBinding()]
param(
    [int[]]$Ports = @(5000, 5001),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-center.log'
)

$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
W "=== 监听端口 ==="
foreach ($line in (Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object { $Ports -contains $_.LocalPort })) {
    $p = Get-Process -Id $line.OwningProcess -ErrorAction SilentlyContinue
    $cl = (Get-CimInstance Win32_Process -Filter "ProcessId=$($line.OwningProcess)" -ErrorAction SilentlyContinue).CommandLine
    W ("port={0} pid={1} proc={2} path={3}" -f $line.LocalPort, $line.OwningProcess, $p.ProcessName, $p.Path)
    W ("  cmdline: {0}" -f $cl)
}

W "=== 相关服务 ==="
Get-Service -ErrorAction SilentlyContinue | Where-Object { $_.Name -match 'SPM|Monitoring|Archive|Center' } |
    ForEach-Object { W ("{0} | {1} | {2}" -f $_.Name, $_.Status, $_.StartType) }

W "=== 计划任务 ==="
Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskName -match 'SPM|Monitoring|Archive|Center' } |
    ForEach-Object { W ("{0} | {1}" -f $_.TaskName, $_.State) }

W "=== 关键目录 ==="
foreach ($d in @('C:\SharePointMonitoring\Api', 'C:\SharePointMonitoring\ApiOnlineOpen', 'C:\SharePointMonitoring\Worker')) {
    if (Test-Path -LiteralPath $d) {
        $exe = Get-ChildItem -LiteralPath $d -Filter '*.exe' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        $dll = Get-ChildItem -LiteralPath $d -Filter 'Monitoring.Api.dll' -ErrorAction SilentlyContinue | Select-Object -First 1
        $web = Join-Path $d 'wwwroot'
        $webTime = if (Test-Path -LiteralPath $web) { (Get-Item -LiteralPath $web).LastWriteTime } else { $null }
        W ("{0} | exe={1} ({2}) | apiDll={3} | wwwroot={4}" -f $d,
            $exe.Name, $exe.LastWriteTime, $dll.LastWriteTime, $webTime)
    } else {
        W ("$d 不存在")
    }
}

W "diag-center-done"
