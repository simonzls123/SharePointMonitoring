<#
.SYNOPSIS
更新 SharePoint Web 应用 web.config 里 ArchiveOnlineOpen:SitePaths（归档占位在线打开/WebDAV 的站点白名单）。

.DESCRIPTION
现场实测（2026-09-22）：192.0.2.1 上模块白名单是 "/sites/ddd"，归档站点 /sites/CodexArchive
不在其中 → 模块不接管，WebDAV/浏览器拿到的是 501 字节占位本身（假"打开成功"、内容不可用）。
本脚本：备份 web.config → 改写 SitePaths → 回收应用池 → 打印结果。

空值语义：SitePaths 留空 = 不限制站点（模块对每个请求都要问一次中心，靠 CacheSeconds 缓解）。
生产建议按"本农场有归档策略的站点"精确配置。

.EXAMPLE
.\Set-OnlineOpenSitePaths.ps1 -SitePaths '/sites/ddd,/sites/CodexArchive'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SitePaths,
    [string]$WebConfig = 'C:\inetpub\wwwroot\wss\VirtualDirectories\80\web.config',
    [string]$AppPool = 'SharePoint - 80',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-onlineopen-sitepaths.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# 设置 SitePaths " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

if (-not (Test-Path -LiteralPath $WebConfig)) { throw "找不到 web.config: $WebConfig" }
$ts = Get-Date -Format 'yyyyMMdd-HHmmss'
Copy-Item -LiteralPath $WebConfig -Destination "$WebConfig.sitepaths-$ts.bak" -Force
W ("已备份 -> " + "$WebConfig.sitepaths-$ts.bak")

$xml = [xml](Get-Content -LiteralPath $WebConfig -Raw)
$node = $xml.SelectSingleNode("//add[@key='ArchiveOnlineOpen:SitePaths']")
if ($node) {
    W ("原值: " + $node.value)
    $node.value = $SitePaths
} else {
    # 没有就插到 appSettings 末尾
    $app = $xml.SelectSingleNode('//appSettings')
    if (-not $app) { throw "web.config 里没有 appSettings 节点" }
    $el = $xml.CreateElement('add')
    $el.SetAttribute('key', 'ArchiveOnlineOpen:SitePaths')
    $el.SetAttribute('value', $SitePaths)
    [void]$app.AppendChild($el)
    W "原值: <不存在，已新增>"
}
$xml.Save($WebConfig)
W ("新值: " + $SitePaths)

try {
    Import-Module WebAdministration -ErrorAction Stop
    Restart-WebAppPool -Name $AppPool -ErrorAction Stop
    W ("已回收应用池: " + $AppPool)
} catch { W ("回收应用池失败: " + $_.Exception.Message) }
W "set-onlineopen-sitepaths-done"
