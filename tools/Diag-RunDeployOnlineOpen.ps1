<#
.SYNOPSIS
在本机（服务器）用与计划任务一致的命令行调用 Deploy-OnlineOpen.ps1，并捕获 stderr/exit code。

.DESCRIPTION
排查"计划任务方式运行秒退 exit=1"：逐步加上参数（status → 带 URL/路径 → 带 -FailOpen:$false），
看是哪一步参数绑定失败。
#>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\diag-rundeploy.log')
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function Run([string]$label, [string[]]$extra) {
    W "--- $label ---"
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', 'C:\SharePointMonitoring\tools\Deploy-OnlineOpen.ps1') + $extra
    W ("  cmd: powershell.exe " + ($a -join ' '))
    $out = & powershell.exe @a 2>&1
    W ("  exit=$LASTEXITCODE")
    foreach ($l in $out) { W ("  | " + $l) }
}

Run 'A: status 无额外参数' @('-Action', 'status')
Run 'B: status + CenterBaseUrl + SitePaths' @('-Action', 'status', '-CenterBaseUrl', 'http://192.0.2.3:5000', '-SitePaths', '/sites/ArchTest01')
Run 'C: status + -FailOpen:$false' @('-Action', 'status', '-CenterBaseUrl', 'http://192.0.2.3:5000', '-SitePaths', '/sites/ArchTest01', '-FailOpen:$false')
Run 'D: status + -FailOpen $false（空格写法）' @('-Action', 'status', '-FailOpen', '$false')
Run 'E: status + -FailOpen false（字符串写法）' @('-Action', 'status', '-FailOpen', 'false')
W "diag-rundeploy-done"
