<#
.SYNOPSIS
摸清目标农场（预期 SP2019）的版本、Web 应用/AAM、站点集、现代体验相关状态。
.NOTES
2026-09-21：用户给了 192.0.2.1 作为 SP2019 环境，用于验证"现代页面/现代库"这条对接路线。
#>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\farm2019.log')
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    $farm = Get-SPFarm
    W ("farm build = " + $farm.BuildVersion.ToString())
    W ("machine = " + $env:COMPUTERNAME)
    foreach ($wa in Get-SPWebApplication) {
        W ("WebApp: " + $wa.Url + " (Name=" + $wa.Name + ")")
        foreach ($aam in Get-SPAlternateURL -WebApplication $wa) { W ("   AAM: " + $aam.IncomingUrl + " zone=" + $aam.Zone) }
    }
    W '--- 站点集 ---'
    foreach ($s in Get-SPSite -Limit 20) {
        $tpl = ''
        try { $tpl = $s.RootWeb.WebTemplate + '#' + $s.RootWeb.Configuration } catch { }
        W ("   " + $s.Url + " | template=" + $tpl + " | compat=" + $s.CompatibilityLevel + " | sizeMB=" + [math]::Round($s.Usage.Storage/1MB,1))
    }
    W '--- 现代体验相关（第一个站点集） ---'
    $site = Get-SPSite -Limit 1
    if ($site) {
        $web = $site.RootWeb
        try {
            W ("   site=" + $site.Url)
            foreach ($p in $web.GetType().GetProperties()) {
                if ($p.Name -match 'Modern|Experience|MinimalDownload') { try { W ("   web." + $p.Name + " = " + $p.GetValue($web,$null)) } catch { } }
            }
            foreach ($l in $web.Lists) {
                $u = ''; try { $u = $l.RootFolder.ServerRelativeUrl } catch { }
                W ("   list: " + $l.Title + " | " + $u + " | baseType=" + $l.BaseType)
            }
        } finally { $web.Dispose() }
    }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'farm2019-done'
