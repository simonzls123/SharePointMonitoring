<#
.SYNOPSIS
在服务器上用"专用计划任务"启动一轮 E2E 真机演练（避免与 Run-OnSharePoint 的临时任务互相干扰）。

.DESCRIPTION
创建并立即启动计划任务 E2E-Run-R<Round>（以农场账号运行，脚本内不含口令），由调用方轮询演练日志。
演练结束后用 tools/Stop-E2EAgents.ps1 清理（或 schtasks /delete /tn E2E-Run-R<round>）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AdminPassword,
    [int]$Round = 1,
    [int]$FileCount = 6,
    [int]$FileSizeKb = 64,
    [int]$Agents = 2,
    [int]$KillFirstAgentAfterSeconds = 0,
    [Parameter(Mandatory = $true)][string]$RoPassword,
    [string]$ToolDir = 'C:\SharePointMonitoring\tools',
    # 允许跑其它演练脚本（默认 E2E-RealRound.ps1），额外参数用 -ExtraArgs 透传
    [string]$ScriptName = 'E2E-RealRound.ps1',
    [string]$ExtraArgs = '',
    [string]$RunAs = 'CONTOSO\svc-monitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\start-e2e-task.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
$task = "E2E-Run-R$Round"
$script = Join-Path $ToolDir $ScriptName
if (-not (Test-Path -LiteralPath $script)) { W "缺少脚本：$script"; W 'start-e2e-task-done'; return }
$runArgs = if ($ExtraArgs) {
    "-NoProfile -ExecutionPolicy Bypass -File `"$script`" $ExtraArgs"
} else {
    "-NoProfile -ExecutionPolicy Bypass -File `"$script`" -Round $Round -FileCount $FileCount -FileSizeKb $FileSizeKb -Agents $Agents -KillFirstAgentAfterSeconds $KillFirstAgentAfterSeconds -RoPassword $RoPassword"
}
W ("创建任务 {0}（以 {1} 运行）" -f $task, $RunAs)
$out = & schtasks /create /tn $task /tr "powershell.exe $runArgs" /sc once /st 23:59 /ru $RunAs /rp $AdminPassword /f 2>&1
W ("create => " + ($out -join ' '))
$out2 = & schtasks /run /tn $task 2>&1
W ("run => " + ($out2 -join ' '))
W 'start-e2e-task-done'
