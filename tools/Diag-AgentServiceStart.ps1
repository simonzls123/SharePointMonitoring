<#
.SYNOPSIS
Agent 服务起不来时的取证明细：SCM 报错、启动尝试的真实异常、进程是否真的在跑。

.DESCRIPTION
2026-09-22 部署后出现"服务状态 Stopped、ExitCode 0、事件日志只有 stop"，需要区分：
  a) Start-Service 根本没被调用/被吞掉；
  b) SCM 拒绝启动（7000/7009/7024）；
  c) 进程起来了但立刻退出（应用自身日志会有记录）。
本脚本对每个服务：读状态 → 显式 Start-Service 并打印异常 → 查 SCM 事件 → 查应用日志。
#>
[CmdletBinding()]
param(
    [string[]]$Services = @('SharePointMonitoring.Agent', 'SharePointMonitoring.SqlCollector', 'SharePointArchiveAgent', 'DocPreview'),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-agent-service-start.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# agent service start probe " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

W "== 服务清单（所有与 agent 相关的服务）=="
Get-Service | Where-Object { $_.Name -match 'SharePointMonitoring|Archive|SqlCollector|DocPreview|Preview' } | ForEach-Object {
    $q = Get-CimInstance Win32_Service -Filter ("Name='" + $_.Name + "'") -ErrorAction SilentlyContinue
    W ("{0,-34} {1,-8} {2,-10} StartName={3,-26} PID={4} binPath={5}" -f $_.Name, $_.Status, $_.StartType, $q.StartName, $q.ProcessId, $q.PathName)
}

W ""
W "== 显式启动尝试 =="
foreach ($n in $Services) {
    $s = Get-Service -Name $n -ErrorAction SilentlyContinue
    if (-not $s) { W ("{0}: 服务不存在" -f $n); continue }
    if ($s.Status -eq 'Running') { W ("{0}: 已在运行" -f $n); continue }
    W ("{0}: 当前 {1}，尝试启动…" -f $n, $s.Status)
    try {
        Start-Service -Name $n -ErrorAction Stop
        Start-Sleep -Seconds 3
        W ("  启动调用成功，状态 = " + (Get-Service -Name $n).Status)
    } catch {
        W ("  启动失败: " + $_.Exception.GetType().Name + " : " + $_.Exception.Message)
        $ie = $_.Exception.InnerException
        while ($ie) { W ("    内层: " + $ie.Message); $ie = $ie.InnerException }
        # SCM 常见错误码
        W ("  service.exe 返回码检查: " + (& sc.exe query $n 2>&1 | Select-String -Pattern 'WIN32_EXIT_CODE|SERVICE_EXIT_CODE|EXIT_CODE' | ForEach-Object { $_.Line.Trim() }))
    }
}

W ""
W "== Service Control Manager 事件（近 60 分钟）=="
try {
    Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager'; StartTime = (Get-Date).AddMinutes(-60) } -MaxEvents 60 -ErrorAction SilentlyContinue |
        Sort-Object TimeCreated -Descending | Select-Object -First 25 |
        ForEach-Object { W ("[{0:HH:mm:ss}] id={1} {2}" -f $_.TimeCreated, $_.Id, (($_.Message -split "`r?`n")[0])) }
} catch { W ("读取 SCM 事件失败: " + $_.Exception.Message) }

W ""
W "== 应用日志（各 Agent 最近写过的文件尾部）=="
foreach ($d in @('C:\ProgramData\SharePointMonitoring\Agent\logs', 'C:\SharePointMonitoring\Agent\logs', 'C:\SharePointMonitoring\SqlCollector\logs', 'C:\ProgramData\SharePointMonitoring\SqlCollector\logs', 'C:\SharePointMonitoring\ArchiveAgent\logs')) {
    if (-not (Test-Path -LiteralPath $d)) { W ("(无目录 " + $d + ")"); continue }
    $f = Get-ChildItem -LiteralPath $d -File -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $f) { W ("(空目录 " + $d + ")"); continue }
    W ("--- " + $f.FullName + "  (" + $f.LastWriteTime + ", " + $f.Length + " bytes)")
    Get-Content -LiteralPath $f.FullName -Tail 8 -Encoding UTF8 -ErrorAction SilentlyContinue | ForEach-Object { W ("    " + $_) }
}

W ""
W "done"
