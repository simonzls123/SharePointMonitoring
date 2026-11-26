<#
.SYNOPSIS
试出 SP2019 的 URL 字段到底接受哪种取值（带空格？带查询串？带描述？）。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-btk47lmfdfj/sites/ddd',
    [string]$LibraryUrl = '/Shared Documents',
    [string]$FieldInternal = 'SpsPreviewLink',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\url-field-values.log'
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
            $item = $null
            foreach ($it in $list.Items) {
                $fr = ''; try { $fr = [string]$it["FileRef"] } catch { }
                if ($fr -like '*.docx') { $item = $it; break }
            }
            if (-not $item) { W '库里没有 docx，先传一个再试'; W 'url-field-values-done'; exit 2 }
            W ("目标项：" + $item["FileLeafRef"])

            $variants = @(
                @{ n = '带空格 + 查询串 + 描述'; v = 'http://192.0.2.1/sites/ddd/Shared Documents/demo2019.docx?spspreview=1, 只读预览' },
                @{ n = '编码路径 + 查询串 + 描述'; v = 'http://192.0.2.1/sites/ddd/Shared%20Documents/demo2019.docx?spspreview=1, 只读预览' },
                @{ n = '编码路径 + 查询串（无描述）'; v = 'http://192.0.2.1/sites/ddd/Shared%20Documents/demo2019.docx?spspreview=1' },
                @{ n = '编码路径（无查询串）'; v = 'http://192.0.2.1/sites/ddd/Shared%20Documents/demo2019.docx' },
                @{ n = '带空格（无查询串）'; v = 'http://192.0.2.1/sites/ddd/Shared Documents/demo2019.docx' }
            )
            foreach ($x in $variants) {
                try {
                    $item[$FieldInternal] = $x.v
                    $item.Update()
                    W ("  成功：" + $x.n + " -> " + $x.v)
                } catch {
                    W ("  失败：" + $x.n + " -> " + $x.v + " | " + $_.Exception.Message.Replace("`r",' ').Replace("`n",' ').Substring(0,[Math]::Min(90,$_.Exception.Message.Length)))
                }
            }
            W ("最终值 = " + $item[$FieldInternal])
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'url-field-values-done'
