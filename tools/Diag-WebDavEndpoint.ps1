<#
.SYNOPSIS
WebDAV 端点可用性 + 重定向器映射矩阵（A14 取证/修复）。

.DESCRIPTION
在 SharePoint 服务器本地执行：
  1) 直接用默认凭据打 OPTIONS / PROPFIND（判断 SP 的 WebDAV 端点本身是否可用、返回哪些 DAV 头）；
  2) 依次尝试映射：主机名 URL、IP URL、IP UNC；
  3) -FixClientParameters：按常见做法写 WebClient 参数（BasicAuthLevel=2、AuthForwardServerList=主机名+IP）后重启 WebClient 再试。
每一步都落日志，便于区分"端点不可用"与"重定向器客户端配置问题"。
#>
[CmdletBinding()]
param(
    [string]$HostName = 'win-0hcos5to4j1',
    [string]$HostIp = '192.0.2.3',
    [string]$LibraryPath = '/sites/ArchTest01/Shared Documents',
    [string]$DriveLetter = 'Y',
    [switch]$FixClientParameters,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-webdavendpoint.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function Probe([string]$url) {
    try {
        $r = Invoke-WebRequest -Uri $url -Method OPTIONS -UseDefaultCredentials -UseBasicParsing -TimeoutSec 30
        return ("OPTIONS {0} => {1} ; DAV={2} ; Allow={3}" -f $url, $r.StatusCode, $r.Headers['DAV'], $r.Headers['Allow'])
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { return ("OPTIONS {0} => {1} ; DAV={2}" -f $url, [int]$resp.StatusCode, $resp.Headers['DAV']) }
        return ("OPTIONS {0} => 异常 {1}" -f $url, $_.Exception.Message)
    }
}
function ProbePropfind([string]$url) {
    try {
        $r = Invoke-WebRequest -Uri $url -Method PROPFIND -Headers @{ Depth = '0' } -UseDefaultCredentials -UseBasicParsing -TimeoutSec 30
        $len = ([string]$r.Content).Length
        return ("PROPFIND {0} => {1}（响应 {2} 字符）" -f $url, $r.StatusCode, $len)
    } catch {
        $resp = $_.Exception.Response
        if ($resp) { return ("PROPFIND {0} => {1}" -f $url, [int]$resp.StatusCode) }
        return ("PROPFIND {0} => 异常 {1}" -f $url, $_.Exception.Message)
    }
}
function TryMap([string]$target) {
    & net use "${DriveLetter}:" /delete /y 2>&1 | Out-Null
    $out = & net use "${DriveLetter}:" $target 2>&1
    $mapped = Test-Path "${DriveLetter}:\"
    $files = if ($mapped) { @(Get-ChildItem "${DriveLetter}:\" -ErrorAction SilentlyContinue).Count } else { -1 }
    & net use "${DriveLetter}:" /delete /y 2>&1 | Out-Null
    return ("net use {0} => {1}（目录项 {2}）：{3}" -f $target, $(if ($mapped) { '成功' } else { '失败' }), $files, ($out -join ' '))
}

$hostUrl = "http://$HostName$LibraryPath"
$ipUrl = "http://$HostIp$LibraryPath"

W "=== 1) WebDAV 端点探测（默认凭据）==="
W ("  " + (Probe "http://$HostName$LibraryPath"))
W ("  " + (Probe "http://$HostIp$LibraryPath"))
W ("  " + (Probe "http://$HostName/"))
W ("  " + (ProbePropfind "http://$HostIp$LibraryPath"))

W "=== 2) 映射矩阵（修复前）==="
W ("  " + (TryMap $hostUrl))
W ("  " + (TryMap $ipUrl))
W ("  " + (TryMap "\\$HostIp\sites\ArchTest01\Shared Documents"))

if ($FixClientParameters) {
    W "=== 3) 写入 WebClient 客户端参数并重启服务 ==="
    $p = 'HKLM:\SYSTEM\CurrentControlSet\Services\WebClient\Parameters'
    Set-ItemProperty -Path $p -Name BasicAuthLevel -Value 2 -Type DWord -ErrorAction Continue
    Set-ItemProperty -Path $p -Name AuthForwardServerList -Value ("$HostName`r`n$HostIp") -Type MultiString -ErrorAction Continue
    $now = Get-ItemProperty -Path $p
    W ("  BasicAuthLevel={0} AuthForwardServerList={1}" -f $now.BasicAuthLevel, ($now.AuthForwardServerList -join ','))
    Restart-Service WebClient -Force -ErrorAction Continue
    Start-Sleep -Seconds 3
    W ("  WebClient = {0}" -f (Get-Service WebClient).Status)
    W "=== 4) 映射矩阵（修复后）==="
    W ("  " + (TryMap $hostUrl))
    W ("  " + (TryMap $ipUrl))
    W ("  " + (TryMap "\\$HostIp\sites\ArchTest01\Shared Documents"))
}
W "diag-webdavendpoint-done"
