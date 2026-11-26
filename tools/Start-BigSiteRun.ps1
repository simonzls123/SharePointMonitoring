<#
.SYNOPSIS
在服务器本地把"大站点深度测试"落成 .cmd 计划任务并启动（避免把带引号的复杂参数塞进 schtasks 被卡住）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AdminPassword,
    [Parameter(Mandatory = $true)][string]$RoPassword,
    [string]$ToolDir = 'C:\SharePointMonitoring\tools',
    [string]$RunAs = 'CONTOSO\svc-monitoring',
    [string]$TaskName = 'E2E-BigSite',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\start-bigsite.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
# 先清理可能的卡住进程（先前 schtasks 提示符卡住的包装进程）
foreach ($p in (Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)) {
    $cl = $p.CommandLine
    if (-not $cl) { continue }
    if ($cl -match 'Start-E2ERoundTask' -or $p.Name -eq 'schtasks.exe') {
        W ("清理卡住进程 PID={0} {1}" -f $p.ProcessId, ($cl.Substring(0, [Math]::Min(90, $cl.Length))))
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
}
$cmdPath = Join-Path $ToolDir 'run-bigsite.cmd'
$inner = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "{0}\E2E-BigSite.ps1" -RoPassword {1}' -f $ToolDir, $RoPassword
$body = @(
    '@echo off',
    ('echo started %DATE% %TIME% > "{0}\bigsite.started"' -f $ToolDir),
    $inner,
    ('echo exit=%ERRORLEVEL% %DATE% %TIME% >> "{0}\bigsite.started"' -f $ToolDir)
) -join "`r`n"
Set-Content -LiteralPath $cmdPath -Value $body -Encoding ASCII
W ("已写入 {0}" -f $cmdPath)
$out = & schtasks /create /tn $TaskName /tr "$cmdPath" /sc once /st 23:59 /ru $RunAs /rp $AdminPassword /f 2>&1
W ("create => " + ($out -join ' '))
$out2 = & schtasks /run /tn $TaskName 2>&1
W ("run => " + ($out2 -join ' '))
W 'start-bigsite-done'
