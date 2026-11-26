<#
.SYNOPSIS
清掉"临时诊断用"的中心 API 进程（Diag-ApiOnTempDb.ps1 留下的那个，默认端口 5099）。

.DESCRIPTION
现场（2026-09-23）：Diag-ApiOnTempDb.ps1 用 `dotnet Monitoring.Api.dll` 起了个临时 API；
远程计划任务被中断后子进程不会退出，继续占用
`_src\src\Monitoring.Api\bin\Release\net10.0\Monitoring.Api.dll`，
导致后续 `dotnet test` 报 MSB3027（文件被 .NET Host 锁定）。

**只按端口定位**（默认 5099），不按进程名杀 `dotnet`——
Worker / 监控 Agent / SqlCollector 都是 dotnet 宿主进程，绝不能误杀。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Kill-DiagApi.ps1 `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\kill-diag-api.log -LogDoneMarker kill-diag-api-done
#>
[CmdletBinding()]
param(
    [int]$Port = 5099,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\kill-diag-api.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# kill-diag-api " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME + " port=" + $Port) -Encoding UTF8

$conns = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)
if ($conns.Count -eq 0) { W ("端口 $Port 上没有监听进程，无需处理") }
foreach ($c in $conns) {
    $p = Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue
    if (-not $p) { continue }
    W ("发现监听 $Port 的进程 PID={0} Name={1} 路径={2}" -f $p.Id, $p.ProcessName, $p.Path)
    try { Stop-Process -Id $p.Id -Force -ErrorAction Stop; W ("  已终止 PID=" + $p.Id) } catch { W ("  终止失败: " + $_.Exception.Message) }
}
Start-Sleep -Seconds 2
$left = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)
W ("处理完成；端口 $Port 仍被监听的数量 = " + $left.Count)
W 'kill-diag-api-done'
