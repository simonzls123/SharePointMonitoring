<#
.SYNOPSIS
只查"一个列表 + 它所在 web"的现代/经典体验开关（快，别遍历所有列表）。
.NOTES
2026-09-21：之前遍历全部列表并反射所有属性会卡住（SP 对象模型里有触发 DB 访问的属性）。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$ListUrl = '/Shared Documents',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\list-experience.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('加载管理单元失败：' + $_.Exception.Message) }
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.OpenWeb()
    try {
        W ("web: " + $web.Url)
        W ("  web.CompatibilityLevel = " + $web.CompatibilityLevel)
        $list = $web.GetList($web.Url.TrimEnd('/') + $ListUrl)
        W ("list: " + $list.Title + " | " + $list.RootFolder.ServerRelativeUrl)
        foreach ($p in $list.GetType().GetProperties()) {
            if ($p.Name -match 'Modern|Experience|Minimal|NoCrawl|DefaultItemOpen') {
                try { W ("  list." + $p.Name + " = " + $p.GetValue($list, $null)) } catch { W ("  list." + $p.Name + " = <读取失败>") }
            }
        }
        try {
            foreach ($k in $list.RootFolder.Properties.Keys) {
                if ($k -match 'xperience|odern|Open') { W ("  bag." + $k + " = " + $list.RootFolder.Properties[$k]) }
            }
        } catch { W ('  读 RootFolder.Properties 失败: ' + $_.Exception.Message) }
        try {
            foreach ($p in $web.GetType().GetProperties()) {
                if ($p.Name -match 'Modern|Experience') { W ("  web." + $p.Name + " = " + $p.GetValue($web, $null)) }
            }
        } catch { }
    } finally { $web.Dispose() }
} finally { $site.Dispose() }
W 'list-experience-done'
