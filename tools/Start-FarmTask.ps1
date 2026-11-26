<#
.SYNOPSIS
通用"在服务器本地把带参脚本落成 .cmd 计划任务并启动"（避免 schtasks /tr 里塞带引号复杂参数被卡住）。

.EXAMPLE
.\Start-FarmTask.ps1 -ScriptName E2E-DeepR2.ps1 -TaskName E2E-DeepR2 `
    -ScriptArguments '-RoPassword <只读账号口令> -OwnerKillAfterSeconds 60' -AdminPassword '<农场账号口令>'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ScriptName,
    [Parameter(Mandatory = $true)][string]$TaskName,
    [Parameter(Mandatory = $true)][string]$AdminPassword,
    [string]$ScriptArguments = '',
    [string]$ToolDir = 'C:\SharePointMonitoring\tools',
    [string]$RunAs = 'CONTOSO\svc-monitoring',
    [string]$LogPath = ''
)
$ErrorActionPreference = 'Continue'
if (-not $LogPath) { $LogPath = Join-Path $ToolDir ("start-{0}.log" -f ($TaskName -replace '[^A-Za-z0-9\-]', '')) }
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
# 清掉可能卡住的 schtasks 包装进程（历史教训：schtasks 交互提示会把任务挂住）
foreach ($p in (Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) {
    if ($p.Name -eq 'schtasks.exe' -and $p.CommandLine -match [regex]::Escape($TaskName)) {
        W ("清理卡住的 schtasks PID={0}" -f $p.ProcessId); Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
}
$cmdName = 'run-' + ($TaskName -replace '[^A-Za-z0-9\-]', '') + '.cmd'
$cmdPath = Join-Path $ToolDir $cmdName
$inner = ('powershell.exe -NoProfile -ExecutionPolicy Bypass -File "{0}\{1}" {2}' -f $ToolDir, $ScriptName, $ScriptArguments).Trim()
$body = @(
    '@echo off',
    ('echo started %DATE% %TIME% > "{0}\{1}.started"' -f $ToolDir, ($TaskName -replace '[^A-Za-z0-9\-]', '')),
    $inner,
    ('echo exit=%ERRORLEVEL% %DATE% %TIME% >> "{0}\{1}.started"' -f $ToolDir, ($TaskName -replace '[^A-Za-z0-9\-]', ''))
) -join "`r`n"
Set-Content -LiteralPath $cmdPath -Value $body -Encoding ASCII
W ("已写入 {0}" -f $cmdPath)
$out = & schtasks /create /tn $TaskName /tr "$cmdPath" /sc once /st 23:59 /ru $RunAs /rp $AdminPassword /f 2>&1
W ("create => " + ($out -join ' '))
$out2 = & schtasks /run /tn $TaskName 2>&1
W ("run => " + ($out2 -join ' '))
W ("{0}-started" -f ($TaskName -replace '[^A-Za-z0-9\-]', ''))
W 'farm-task-started'
