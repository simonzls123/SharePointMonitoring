<#
.SYNOPSIS
在目标机上以子进程方式运行另一个 PowerShell 脚本，并把它的**全部输出（含错误、退出码）**写进日志。

.DESCRIPTION
用途：诊断"计划任务里脚本 0.2 秒退出、日志为空"——这类问题通常是参数绑定/解析失败，
直接用 -File 调用时错误只写到任务的控制台（没人看）。这里改成子进程 + 2>&1 + $LASTEXITCODE 落盘。

.EXAMPLE
.\Run-CaptureChild.ps1 -ChildScript C:\SharePointMonitoring\tools\X.ps1 -ChildArgs "-A 1 -B 2"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ChildScript,
    [string]$ChildArgs = '',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\run-capture-child.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# capture child " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
W ('子脚本: ' + $ChildScript)
W ('参数: ' + $ChildArgs)
$ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
if (-not (Test-Path -LiteralPath $ps)) { $ps = 'powershell.exe' }
$argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $ChildScript)
if (-not [string]::IsNullOrWhiteSpace($ChildArgs)) {
    foreach ($a in ($ChildArgs -split '\s+')) { if ($a) { $argList += $a } }
}
$out = & $ps @argList 2>&1
$code = $LASTEXITCODE
W ('--- 子进程输出（退出码 ' + $code + '）---')
foreach ($line in $out) { W ('  ' + $line) }
W 'run-capture-child-done'
