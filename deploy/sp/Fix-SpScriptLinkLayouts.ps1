<#
.SYNOPSIS
把 SPS-ARCHIVED-OPEN 的 ScriptLink 从"外部绝对 URL"改成 SharePoint 站内 layouts 路径。

.DESCRIPTION
现场事故（2026-09-21 00:1x）：ScriptSrc 用了 http://192.0.2.3:5000/sps-archived-open.js，
SharePoint 的 ScriptLink 控件渲染时要求"站内文件"才能生成 cached secure URL，于是抛：
  Microsoft.SharePoint.SPException: 无法为"…/sps-archived-open.js"生成缓存安全 URL，找不到该文件
→ 整页 HttpUnhandledException，文档库列表变空白（标题"错误"）。

修法：把 js 复制到 16\TEMPLATE\LAYOUTS\，ScriptSrc 用 /_layouts/15/sps-archived-open.js。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$SourceJs = 'C:\SharePointMonitoring\Api\wwwroot\sps-archived-open.js',
    [string]$ActionName = 'SpsArchivedOpen',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\sp-scriptlink.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('加载管理单元失败：' + $_.Exception.Message) }

$layouts = 'C:\Program Files\Common Files\Microsoft Shared\Web Server Extensions\16\TEMPLATE\LAYOUTS'
$dest = Join-Path $layouts 'sps-archived-open.js'
W '=== 1. 复制脚本到 LAYOUTS ==='
if (-not (Test-Path -LiteralPath $SourceJs)) { W ("FATAL 源文件不存在：" + $SourceJs); W 'fix-done'; exit 2 }
Copy-Item -LiteralPath $SourceJs -Destination $dest -Force
W ("已复制 -> {0}（{1} 字节）" -f $dest, (Get-Item $dest).Length)

W '=== 2. 先移除有问题的自定义操作（保证页面可用）==='
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.RootWeb
    try {
        foreach ($a in @($web.UserCustomActions | Where-Object { $_.Name -eq $ActionName })) { $a.Delete(); W ("已删除：" + $a.Name) }
        $web.Update()
        W '=== 3. 重新注册（站内路径）==='
        $ca = $web.UserCustomActions.Add()
        $ca.Name = $ActionName
        $ca.Location = 'ScriptLink'
        $ca.ScriptSrc = '/_layouts/15/sps-archived-open.js'
        $ca.Title = 'SPS-ARCHIVED-OPEN'
        $ca.Description = '归档文档点击走浏览器在线预览'
        $ca.Sequence = 1000
        $ca.Update()
        $web.Update()
        foreach ($a in @($web.UserCustomActions | Where-Object { $_.Name -eq $ActionName })) {
            W ("  校验 Name={0} Location={1} ScriptSrc={2}" -f $a.Name, $a.Location, $a.ScriptSrc)
        }
    } finally { $web.Dispose() }
} finally { $site.Dispose() }

W '=== 4. 自检：抓一次文档库页面 ==='
try {
    $wc = New-Object System.Net.WebClient
    $wc.UseDefaultCredentials = $true
    $html = $wc.DownloadString('http://win-0hcos5to4j1/sites/ArchTest01/Shared Documents/Forms/AllItems.aspx')
    W ("  页面长度 {0}；含错误页={1}；含 sps-archived-open={2}" -f $html.Length, ($html -match 'document\.title = "\\u9519\\u8BEF"'), ($html -match 'sps-archived-open'))
} catch { W ('  页面抓取失败：' + $_.Exception.Message) }
W 'fix-done'
