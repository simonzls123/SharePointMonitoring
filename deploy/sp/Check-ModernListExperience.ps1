<#
.SYNOPSIS
查看/切换文档库的"现代（新）体验"，用来确认站点脚本在现代界面下是否还会被注入。

.DESCRIPTION
输出 web / list 上与"现代体验"相关的属性；-Action enable|disable 用于切换 dp-demo 所在库的体验，便于真机对比测试。

用法（在 SharePoint 服务器上）：
  -Action show
  -Action enable  -ListTitle 'Documents'      # 切现代
  -Action disable -ListTitle 'Documents'      # 切经典
#>
[CmdletBinding()]
param(
    [ValidateSet('show', 'enable', 'disable')][string]$Action = 'show',
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$ListTitle = 'Documents',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\modern-list.log'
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
        W ("站点：{0}" -f $web.Url)
        W '--- web 上与现代体验相关的属性 ---'
        foreach ($p in $web.GetType().GetProperties()) {
            if ($p.Name -match 'Modern|Experience|MinimalDownload|NoScript') {
                try { W ("  web.{0} = {1}" -f $p.Name, $p.GetValue($web, $null)) } catch { }
            }
        }
        W '--- 全部列表：现代/体验相关标记 ---'
        foreach ($l in $web.Lists) {
            $mark = @()
            foreach ($p in $l.GetType().GetProperties()) {
                if ($p.Name -match 'Modern|Experience|Minimal') {
                    try { $mark += ($p.Name + '=' + $p.GetValue($l, $null)) } catch { }
                }
            }
            $bag = @()
            try {
                foreach ($k in $l.RootFolder.Properties.Keys) {
                    if ($k -match 'xperience|odern') { $bag += ($k + '=' + $l.RootFolder.Properties[$k]) }
                }
            } catch { }
            W ("  列表: {0} | {1} | props=[{2}] | bag=[{3}]" -f $l.Title, $l.RootFolder.ServerRelativeUrl, ($mark -join ','), ($bag -join ','))
        }
        $list = $null
        foreach ($l in $web.Lists) { if ($l.Title -eq $ListTitle -or $l.RootFolder.Name -eq $ListTitle -or $l.RootFolder.ServerRelativeUrl -eq $ListTitle) { $list = $l; break } }
        if (-not $list) { W ("（参数 ListTitle 未匹配到列表：{0}）" -f $ListTitle) }
        if ($Action -ne 'show') {
            $val = ($Action -eq 'enable')
            $prop = $list.GetType().GetProperty('EnableModernListExperience')
            if ($prop -and $prop.CanWrite) {
                $prop.SetValue($list, $val, $null); $list.Update()
                W ("已把 EnableModernListExperience 设为 {0}" -f $val)
            } else {
                W '该列表没有可写的 EnableModernListExperience 属性（此版本不支持 API 切换，只能在 UI 里切体验或改 Web 级别的 ListExperience 设置）'
            }
        }
    } finally { $web.Dispose() }
} finally { $site.Dispose() }
W 'modern-list-done'
