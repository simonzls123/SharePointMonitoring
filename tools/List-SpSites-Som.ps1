<#
.SYNOPSIS
用服务器对象模型列出**本机所在农场**的网站集（含内容库与文档数），供归档 Agent 配置 SiteUrls。

.DESCRIPTION
直连配置库的方式只能看到 archive_ro 有权限的那个配置库；多农场环境下会看错。
SOM 是本机农场的权威视图。只读。
#>
[CmdletBinding()]
param(
    [int]$Top = 30,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sp-sites-som.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 本机农场网站集 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
W ("farm: " + ([Microsoft.SharePoint.Administration.SPFarm]::Local.Name))
W ("host: " + $env:COMPUTERNAME)
$sites = Get-SPSite -Limit All -ErrorAction SilentlyContinue
W ("网站集总数: " + @($sites).Count)
$i = 0
foreach ($s in $sites) {
    $i++
    if ($i -gt $Top) { break }
    $dbs = @()
    try { $dbs = @($s.ContentDatabase.Name) } catch { }
    $lists = 0
    try { $lists = @($s.RootWeb.Lists | Where-Object { $_.BaseTemplate -eq 101 }).Count } catch { }
    W ("{0,-60} 文档库={1} 内容库={2} 站集大小={3} MB" -f $s.Url, $lists, ($dbs -join ','), [math]::Round($s.Usage.Storage / 1MB, 2))
}
W "list-spsites-som-done"
