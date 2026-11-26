<#
.SYNOPSIS
在站点集上注册/移除 SPS-ARCHIVED-OPEN 脚本（ScriptLink 用户自定义操作）。

.DESCRIPTION
作用：让文档库列表里"已归档快捷方式"的点击走浏览器请求（→ WFE 模块 302 → DocPreview 预览页），
而不是被 SharePoint 客户端脚本交给本机 Office / 或什么也不做。

用法（在 SharePoint 服务器上）：
  -Action add    -SiteUrl http://win-0hcos5to4j1/sites/ArchTest01 -ScriptSrc http://192.0.2.3:5000/sps-archived-open.js
  -Action list   -SiteUrl ...
  -Action remove -SiteUrl ...
#>
[CmdletBinding()]
param(
    [ValidateSet('add', 'remove', 'list')][string]$Action = 'add',
    [Parameter(Mandatory = $true)][string]$SiteUrl,
    [string]$ScriptSrc = 'http://192.0.2.3:5000/sps-archived-open.js',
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

$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.RootWeb
    try {
        W ("站点集：{0}（{1}）" -f $web.Url, $web.Title)
        $existing = @($web.UserCustomActions | Where-Object { $_.Name -eq $ActionName })
        if ($Action -eq 'list') {
            $all = @($web.UserCustomActions)
            W ("自定义操作共 {0} 个：" -f $all.Count)
            foreach ($a in $all) { W ("  Name={0} Location={1} ScriptSrc={2} Sequence={3}" -f $a.Name, $a.Location, $a.ScriptSrc, $a.Sequence) }
        }
        elseif ($Action -eq 'remove') {
            foreach ($a in $existing) { $a.Delete(); W ("已删除：{0}" -f $a.Name) }
            $web.Update()
            W 'remove-done'
        }
        else {
            foreach ($a in $existing) { $a.Delete(); W "已删除旧的自定义操作（准备重建）" }
            $ca = $web.UserCustomActions.Add()
            $ca.Name = $ActionName
            $ca.Location = 'ScriptLink'
            $ca.ScriptSrc = $ScriptSrc
            $ca.Title = 'SPS-ARCHIVED-OPEN'
            $ca.Description = '归档文档点击走浏览器在线预览'
            $ca.Sequence = 1000
            $ca.Update()
            $web.Update()
            W ("已注册：ScriptSrc={0}" -f $ScriptSrc)
            foreach ($a in @($web.UserCustomActions | Where-Object { $_.Name -eq $ActionName })) {
                W ("  校验 Name={0} Location={1} ScriptSrc={2} Sequence={3}" -f $a.Name, $a.Location, $a.ScriptSrc, $a.Sequence)
            }
            W 'add-done'
        }
    } finally { $web.Dispose() }
} finally { $site.Dispose() }
