<#
.SYNOPSIS
查看/调整 SharePoint Web 应用的 IIS 认证设置（归档只读代理需要 Windows 身份，A14/A16）。

.DESCRIPTION
现场事实（2026-09-19）：该 Web 应用**允许匿名**，导致：
  - WFE 模块在匿名请求上拿不到用户身份 → 中心按设计返回 401（"打开归档内容需要 Windows/AD 身份认证"）；
  - WebDAV 重定向器映射后读取归档文件失败（写仍被 FailOpen=false 保护）。
归档只读打开要求 Windows/AD 身份（PRD v3 R8），因此部署时应**关闭匿名**（或为客户端另开需认证的区域）。

本脚本：-Action show 打印现状；-Action disableAnonymous 关闭匿名并回收应用池；-Action enableAnonymous 还原。
#>
[CmdletBinding()]
param(
    [ValidateSet('show', 'disableAnonymous', 'enableAnonymous')][string]$Action = 'show',
    [string]$SiteName = 'SharePoint - 80',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\siteauth.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
Import-Module WebAdministration -ErrorAction SilentlyContinue

function Show-Auth {
    $anon = Get-WebConfigurationProperty -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name enabled -PSPath "IIS:\Sites\$SiteName" -ErrorAction SilentlyContinue
    $win = Get-WebConfigurationProperty -Filter 'system.webServer/security/authentication/windowsAuthentication' -Name enabled -PSPath "IIS:\Sites\$SiteName" -ErrorAction SilentlyContinue
    W ("站点 {0}：anonymousAuthentication={1} windowsAuthentication={2}" -f $SiteName, $anon.Value, $win.Value)
}

W "=== 现状 ==="
Show-Auth

if ($Action -eq 'disableAnonymous') {
    W "=== 关闭匿名认证 ==="
    Set-WebConfigurationProperty -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name enabled -Value False -PSPath "IIS:\Sites\$SiteName" -ErrorAction Continue
    # IIS 的 anonymousAuthentication 段默认在 applicationHost.config 层被锁定，站点级设置常被静默忽略（现场实测）；
    # 用 appcmd 提交到 apphost 才是权威写法。
    $appcmd = Join-Path $env:SystemRoot 'System32\inetsrv\appcmd.exe'
    if (Test-Path -LiteralPath $appcmd) {
        $out = & $appcmd set config $SiteName /section:anonymousAuthentication /enabled:false /commit:apphost 2>&1
        W ("appcmd: " + ($out -join ' '))
    }
    Show-Auth
    W "回收应用池 …"
    Restart-WebAppPool -Name 'SharePoint - 80' -ErrorAction Continue
    Start-Sleep -Seconds 5
    W "完成"
}
if ($Action -eq 'enableAnonymous') {
    W "=== 还原匿名认证 ==="
    Set-WebConfigurationProperty -Filter 'system.webServer/security/authentication/anonymousAuthentication' -Name enabled -Value True -PSPath "IIS:\Sites\$SiteName" -ErrorAction Continue
    $appcmd = Join-Path $env:SystemRoot 'System32\inetsrv\appcmd.exe'
    if (Test-Path -LiteralPath $appcmd) {
        $out = & $appcmd set config $SiteName /section:anonymousAuthentication /enabled:true /commit:apphost 2>&1
        W ("appcmd: " + ($out -join ' '))
    }
    Show-Auth
    Restart-WebAppPool -Name 'SharePoint - 80' -ErrorAction Continue
    Start-Sleep -Seconds 5
    W "完成"
}
W "siteauth-done"
