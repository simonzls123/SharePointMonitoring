<#
.SYNOPSIS
查 2019 上 /sites/ddd 文档库的文件与"归档预览"列状态（确认上传/加列到底做了没有）。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-btk47lmfdfj/sites/ddd',
    [string]$LibraryUrl = '/Shared Documents',
    [string]$FieldInternal = 'SpsPreviewLink',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\ddd-library.log'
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
            W ("web=" + $web.Url + " | template=" + $web.WebTemplate + "#" + $web.Configuration)
            $list = $web.GetList($web.Url.TrimEnd('/') + $LibraryUrl)
            W ("库：" + $list.Title + " | " + $list.RootFolder.ServerRelativeUrl + " | 项数=" + $list.ItemCount)
            W ("字段 " + $FieldInternal + " 存在=" + $list.Fields.ContainsField($FieldInternal))
            if ($list.Fields.ContainsField($FieldInternal)) {
                $f = $list.Fields[$FieldInternal]
                W ("  字段标题=" + $f.Title + " | 默认视图含它=" + ($list.DefaultView.ViewFields -contains $FieldInternal))
            }
            W '--- 文件（前 8 个） ---'
            $i = 0
            foreach ($it in $list.Items) {
                $fr = ''; try { $fr = [string]$it["FileRef"] } catch { }
                if ([string]::IsNullOrWhiteSpace($fr)) { continue }
                $v = ''
                try { $v = [string]$it[$FieldInternal] } catch { }
                W ("  " + $it["FileLeafRef"] + " | " + $it["FileSize"] + "B | 修改=" + $it["Modified"] + " | 作者=" + $it["Author"] + " | 预览列=" + $v)
                if (++$i -ge 8) { break }
            }
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'ddd-library-done'
