<#
.SYNOPSIS
一次性回答两件事：本农场是什么版本（有没有"现代界面"）、目标列表停在经典还是新体验。
.NOTES
所有关键输出都先写日志再继续，避免中途异常导致"日志空白、看不出跑到哪"。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\farm-modern.log'
)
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
    W ("farm products = " + (($farm.Products | ForEach-Object { $_.DisplayName + ' ' + $_.Version }) -join ' / '))
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            W ("web = " + $web.Url + " | CompatibilityLevel = " + $web.CompatibilityLevel + " | Template = " + $web.WebTemplate + "#" + $web.Configuration)
            $target = $null
            foreach ($l in $web.Lists) {
                $u = ''
                try { $u = $l.RootFolder.ServerRelativeUrl } catch { }
                if ($u -eq '/Shared Documents') { $target = $l; break }
            }
            if ($target) {
                W ("list = " + $target.Title + " | " + $target.RootFolder.ServerRelativeUrl)
                foreach ($name in @('EnableModernListExperience', 'ListExperience', 'DefaultItemOpen', 'NoCrawl')) {
                    $p = $target.GetType().GetProperty($name)
                    if ($p) { try { W ("  list." + $name + " = " + $p.GetValue($target, $null)) } catch { W ("  list." + $name + " = <err>") } }
                    else { W ("  list." + $name + " = <该版本没有这个属性>") }
                }
            } else { W '没找到 /Shared Documents 列表' }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch {
    W ('未捕获异常: ' + $_.Exception.GetType().Name + ': ' + $_.Exception.Message)
}
W 'farm-modern-done'
