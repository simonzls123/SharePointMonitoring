<#
.SYNOPSIS
清掉服务器上**孤儿 testhost 进程**（上一次 dotnet test 被中断后残留的测试宿主）。

.DESCRIPTION
现场（2026-09-23）：在服务器上跑 net10 测试时用 Ctrl+C / 中断远程任务后，
`testhost` 进程不会随计划任务一起退出，继续占着
`tests\Monitoring.Api.Tests\bin\Release\net10.0\*.dll`，
于是下一次 `dotnet test` 直接 MSB3027/MSB3021（"文件被 testhost (xxxx) 锁定"）构建失败，
看起来像"测试全挂了"。本脚本只终止名为 `testhost` 的进程（不影响任何服务/业务进程），
并打印终止前后的进程清单。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Kill-OrphanTestHosts.ps1 `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\kill-testhosts.log -LogDoneMarker kill-testhosts-done
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\kill-testhosts.log',
    [int]$OlderThanSeconds = 0
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# kill-orphan-testhosts " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$procs = @(Get-Process -Name testhost -ErrorAction SilentlyContinue)
W ("发现 testhost 进程 " + $procs.Count + " 个")
foreach ($p in $procs) {
    $age = $null
    try { $age = [int]((Get-Date) - $p.StartTime).TotalSeconds } catch { }
    W ("  PID={0} 启动={1} 已运行={2}s 内存={3:N0}MB" -f $p.Id, $(try { $p.StartTime.ToString('HH:mm:ss') } catch { '?' }), $age, ($p.WorkingSet64 / 1MB))
}
$killed = 0
foreach ($p in $procs) {
    if ($OlderThanSeconds -gt 0) {
        try { if (((Get-Date) - $p.StartTime).TotalSeconds -lt $OlderThanSeconds) { W ("  跳过（太新）PID=" + $p.Id); continue } } catch { }
    }
    try { Stop-Process -Id $p.Id -Force -ErrorAction Stop; $killed++; W ("  已终止 PID=" + $p.Id) }
    catch { W ("  终止失败 PID=" + $p.Id + "：" + $_.Exception.Message) }
}
Start-Sleep -Seconds 2
$left = @(Get-Process -Name testhost -ErrorAction SilentlyContinue)
W ("已终止 {0} 个；剩余 {1} 个" -f $killed, $left.Count)
W 'kill-testhosts-done'
