<#
.SYNOPSIS
查文档库的视图字段状态，确认"归档预览"列为什么没渲染出来。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryUrl = '/Shared Documents',
    [string]$FieldInternal = 'SpsPreviewLink',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\view-fields.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            $list = $web.GetList($web.Url.TrimEnd('/') + $LibraryUrl)
            W ("库：" + $list.Title + " | 字段存在=" + $list.Fields.ContainsField($FieldInternal))
            if ($list.Fields.ContainsField($FieldInternal)) {
                $f = $list.Fields[$FieldInternal]
                W ("  字段：" + $f.Title + " | InternalName=" + $f.InternalName + " | Type=" + $f.Type + " | Id=" + $f.Id)
            }
            W ("视图数=" + $list.Views.Count + " | DefaultView=" + $list.DefaultView.Title)
            # 先快照再遍历：边枚举 SPViewCollection 边 Update 会抛 "Collection was modified"（实测）
            $views = @()
            foreach ($v in $list.Views) { $views += $v }
            foreach ($v in $views) {
                $has = $v.ViewFields -contains $FieldInternal
                W ("  视图：" + $v.Title + " | Default=" + $v.DefaultView + " | 含字段=" + $has + " | 字段数=" + $v.ViewFields.Count)
                if (-not $has -and $v.Title -eq $list.DefaultView.Title) {
                    $v.ViewFields.Add($FieldInternal); $v.Update(); W ('    → 已补进该视图')
                }
            }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'view-fields-done'
