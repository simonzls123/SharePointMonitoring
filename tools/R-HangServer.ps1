<#
.SYNOPSIS
"挂起服务器"：接受 TCP 连接但**永远不回应**，用于制造 HTTP 客户端超时（回归验证"超时不该打死工作槽"）。

.DESCRIPTION
现场缺陷（2026-09-22）：归档 Agent 的工作槽循环把 `TaskCanceledException`（HttpClient 超时）
当成"服务停机"直接 break，且不打日志 → 心跳/FastScan 照常跑，但**再也不领取任务**
（实测 job #23751 从 14:47 一直 ArchivePending，重启服务才恢复）。

本脚本用"接受连接但不回应"的方式稳定复现超时：把 Agent 的 CenterBaseUrl 临时指向本端口即可。
#>
[CmdletBinding()]
param(
    [int]$Port = 5099,
    [int]$Seconds = 180,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\r-hang-server.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# hang server " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " port=" + $Port + " seconds=" + $Seconds) -Encoding UTF8
$listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port)
try { $listener.Start() } catch { W ('!!! 监听失败：' + $_.Exception.Message); W 'r-hang-server-done'; return }
W ('监听 127.0.0.1:{0}，接受连接但不回应，持续 {1}s' -f $Port, $Seconds)
$clients = New-Object System.Collections.ArrayList
$deadline = (Get-Date).AddSeconds($Seconds)
$accepted = 0
while ((Get-Date) -lt $deadline) {
    try {
        while ($listener.Pending()) { $c = $listener.AcceptTcpClient(); [void]$clients.Add($c); $accepted++; W ('  已接受连接 ' + $accepted) }
    } catch { }
    Start-Sleep -Milliseconds 200
}
foreach ($c in $clients) { try { $c.Close() } catch { } }
try { $listener.Stop() } catch { }
W ('结束：共接受 ' + $accepted + ' 个连接（都未回应，客户端应超时）')
W 'r-hang-server-done'
