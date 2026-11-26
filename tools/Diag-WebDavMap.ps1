<#
.SYNOPSIS
诊断"WebDAV 映射失败（系统错误 67）"：代理、WebClient 客户端参数、以及 URL/UNC 两种映射方式。

.DESCRIPTION
在 SharePoint 服务器本地执行。按顺序打印：
  1) WinHTTP 代理（WebClient 走它；内网名被代理劫持就会报 67）
  2) WebClient 关键注册表项（BasicAuthLevel / AuthForwardServerList / FileSizeLimitInBytes）
  3) 三种映射尝试：库 URL、UNC 形式、带 --no-proxy 语义的显式凭据形式
结果供后续修复（BasicAuthLevel=2 + AuthForwardServerList）参考。
#>
[CmdletBinding()]
param(
    [string]$LibraryUrl = 'http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents',
    [string]$UncUrl = '\\win-0hcos5to4j1\sites\ArchTest01\Shared Documents',
    [string]$DriveLetter = 'Y',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-webdavmap.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

W "=== 1) WinHTTP 代理 ==="
foreach ($l in (& netsh winhttp show proxy 2>&1)) { W ("  " + $l) }
W ("WinINet 代理（HKCU）：Enable={0}" -f (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue).ProxyEnable)

W "=== 2) WebClient 客户端参数 ==="
$p = 'HKLM:\SYSTEM\CurrentControlSet\Services\WebClient\Parameters'
$props = Get-ItemProperty -Path $p -ErrorAction SilentlyContinue
foreach ($k in 'BasicAuthLevel', 'AuthForwardServerList', 'FileSizeLimitInBytes', 'SupportLocking', 'UseBasicAuth') {
    W ("  {0} = {1}" -f $k, ($(if ($props.PSObject.Properties.Name -contains $k) { $props.$k } else { '(未设置)' })))
}
$svc = Get-Service WebClient -ErrorAction SilentlyContinue
W ("  WebClient 服务 = {0}" -f $(if ($svc) { $svc.Status } else { '不存在' }))

W "=== 3) 映射尝试 ==="
& net use "${DriveLetter}:" /delete /y 2>&1 | Out-Null

W "--- 3a) 库 URL ---"
$a = & net use "${DriveLetter}:" $LibraryUrl 2>&1
W ("  " + ($a -join ' '))
W ("  结果：{0}" -f $(if (Test-Path "${DriveLetter}:\") { '成功' } else { '失败' }))
& net use "${DriveLetter}:" /delete /y 2>&1 | Out-Null

W "--- 3b) UNC 形式 ---"
$b = & net use "${DriveLetter}:" $UncUrl 2>&1
W ("  " + ($b -join ' '))
W ("  结果：{0}" -f $(if (Test-Path "${DriveLetter}:\") { '成功' } else { '失败' }))
& net use "${DriveLetter}:" /delete /y 2>&1 | Out-Null

W "--- 3c) 说明 ---"
W "  本机就是 SP 服务器，映射依赖 WebClient 的凭据转发（NTLM）；若 3a/3b 均失败，看第 1/2 节的代理与 BasicAuthLevel"

W "diag-webdavmap-done"
