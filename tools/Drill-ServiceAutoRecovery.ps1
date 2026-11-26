<#
.SYNOPSIS
演练：把服务进程**强杀**（不是正常停止），验证 SCM 失败动作是否让它自己起来，并恢复采集。

.DESCRIPTION
前提：`tools/Set-AgentServiceRecovery.ps1` 已给服务配上 restart/60000 的失败动作。
做法：
  1) 记录 PID/状态；
  2) `Stop-Process -Force` 强杀（模拟崩溃，SCM 会当成失败）；
  3) 立刻读状态与退出码；
  4) 轮询最多 WaitSeconds，看服务是否**在没有人干预的情况下**回到 Running；
  5) 对比新旧 PID 并给"是否恢复采集"的证据（事件日志/入库新鲜度）。

.EXAMPLE
.\Run-OnSharePoint.ps1 -ScriptPath .\tools\Drill-ServiceAutoRecovery.ps1 -ScriptArguments '-ServiceName SharePointMonitoring.Agent -ProcessName Monitoring.Agent' -LogFile C:\SharePointMonitoring\tools\drill-service-recovery.log -LogDoneMarker drill-service-recovery-done
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [string]$ProcessName = 'Monitoring.Agent',
    [int]$WaitSeconds = 150,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-service-recovery.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 服务崩溃自愈演练 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) { W ("!!! 服务不存在 " + $ServiceName); W "drill-service-recovery-done"; exit 1 }
$q0 = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
W ("== 0. 演练前：{0} 状态={1} PID={2}" -f $ServiceName, $svc.Status, $q0.ProcessId)
$rules = (& sc.exe qfailure $ServiceName 2>&1) | Where-Object { $_ -match 'RESET_PERIOD|重启动|RESTART' } | ForEach-Object { $_.Trim() }
W ("  失败动作: " + ($rules -join ' ; '))

W ""
W "== 1. 强杀进程（模拟崩溃，不是正常停止）=="
$ps = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue
if (-not $ps) { W ("  没找到进程 " + $ProcessName + "，改用服务 PID"); }
$targetPid = if ($ps) { $ps.Id } else { [int]$q0.ProcessId }
W ("  目标 PID = {0}" -f $targetPid)
$killedAt = Get-Date
try { Stop-Process -Id $targetPid -Force -ErrorAction Stop; W "  已强杀" } catch { W ("  强杀失败: " + $_.Exception.Message) }
Start-Sleep -Seconds 3
$s1 = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
$q1 = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
W ("  强杀后 3s：状态={0} PID={1} ExitCode={2}（非 0 表示异常退出）" -f $s1.Status, $q1.ProcessId, $q1.ExitCode)

W ""
W ("== 2. 等它自己起来（最多 {0}s，不人工干预）==" -f $WaitSeconds)
$deadline = (Get-Date).AddSeconds($WaitSeconds)
$recovered = $false
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 5
    $s = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($s -and $s.Status -eq 'Running') {
        $q2 = Get-CimInstance Win32_Service -Filter ("Name='" + $ServiceName + "'") -ErrorAction SilentlyContinue
        $elapsed = [int]((Get-Date) - $killedAt).TotalSeconds
        W ("  已恢复：状态=Running 新 PID={0}，距强杀 {1}s（PID 变化：{2}）" -f $q2.ProcessId, $elapsed, ($q2.ProcessId -ne $targetPid))
        $recovered = $true
        break
    }
    W ("    …仍是 {0}" -f ($(if ($s) { $s.Status } else { 'NotFound' })))
}
if (-not $recovered) { W "  !!! 超时未自动恢复（生产上这意味着服务会一直停着）" }

W ""
W "== 3. 恢复后的工作证据 =="
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $killedAt } -MaxEvents 120 -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -match 'Monitoring|Archive|SqlCollector' } |
        Select-Object -First 6 |
        ForEach-Object { W ("  [{0:HH:mm:ss}] {1}: {2}" -f $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Skip 2 -First 1)) }
} catch { }
W "drill-service-recovery-done"
