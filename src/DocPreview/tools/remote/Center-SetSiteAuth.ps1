<#
.SYNOPSIS
设置归档中心站点（SharePointMonitoring）的 IIS 认证模式。

.DESCRIPTION
两种模式，对应两种互斥的"身份来源"：

  -Mode app  （默认，现场可用形态）
    匿名开、Windows 关。身份由**应用自己**决定：
      · WFE 上的 Archive.OnlineOpen 模块调中心时带 `X-User` 头 → 中心用它做审计/权限；
      · 这个模式是"服务端到服务端"调用能通过的前提（模块没有 Windows 凭据可发）。
    注意：切到 -Mode iis 会让模块的解析调用 401，SP 端会退化成"放行占位"（实测 2026-09-21 00:09）。

  -Mode iis
    匿名关、Windows 开。IIS/ANCM 直接认证，浏览器能拿到真实域身份；
    但模块的服务端调用没有凭据 → 解析失败。**只在需要浏览器直连且模块停用时使用。**

用法（经 tools/Run-OnSharePoint.ps1 在服务器上执行）：
  -ScriptArguments "-Mode app"
#>
[CmdletBinding()]
param(
    [ValidateSet('app', 'iis')][string]$Mode = 'app',
    [string]$SiteName = 'SharePointMonitoring',
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$HealthUrl = 'http://127.0.0.1:5000/health',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\center-auth.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

$appcmd = Join-Path $env:SystemRoot 'System32\inetsrv\appcmd.exe'
if ($Mode -eq 'app') { $anon = 'true'; $win = 'false' } else { $anon = 'false'; $win = 'true' }

W ("=== 设置 $SiteName：anonymous=$anon windows=$win ===")
foreach ($pair in @(@('windowsAuthentication', $win), @('anonymousAuthentication', $anon))) {
    $out = & $appcmd set config $SiteName /section:system.webServer/security/authentication/$($pair[0]) /enabled:$($pair[1]) /commit:apphost 2>&1
    W ("  $($pair[0])=$($pair[1]) -> " + (($out | Out-String) -replace '\s+', ' ').Trim())
}

try {
    Import-Module WebAdministration -ErrorAction Stop
    Restart-WebAppPool -Name $AppPool -ErrorAction Stop
    W ("recycled " + $AppPool)
} catch { W ('应用池回收失败：' + $_.Exception.Message) }

W '=== 健康检查 ==='
$ok = $false
for ($i = 1; $i -le 20; $i++) {
    Start-Sleep -Seconds 3
    try {
        $r = Invoke-WebRequest -Uri $HealthUrl -UseBasicParsing -TimeoutSec 8
        W ("  [$i] HTTP " + $r.StatusCode + ' ' + (($r.Content -replace '\s+', ' ')).Substring(0, [Math]::Min(120, $r.Content.Length)))
        if ($r.StatusCode -eq 200) { $ok = $true; break }
    } catch { W ("  [$i] " + $_.Exception.Message) }
}
W ('health ok: ' + $ok)
W 'center-auth-done'
