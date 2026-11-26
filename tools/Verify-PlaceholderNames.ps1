<#
.SYNOPSIS
验证"归档不改文件名"：SP 端占位名 vs 归档项名 vs 归档存储 blob 名 vs 只读打开返回的 Content-Type。

.DESCRIPTION
现场疑问（2026-09-19）："你是不是把文件都改成 .bin 了？那样 Office Online 肯定打不开。"
事实：`.bin` 只是**归档存储服务器上的内部 blob 文件名**（`<archiveId>.bin`，编号式，用户看不到）；
SP 里的占位**保持原名原扩展名**（.docx/.xlsx/... 原样），归档项/清单里也记着原名与内容类型。
本脚本对指定目录逐个文件打印这四项，作为证据。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$FolderServerRelativeUrl,
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$ArchiveRoot = 'C:\SharePointMonitoring\Archive',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\verify-placeholder-names.log'
)
$ErrorActionPreference = 'Continue'
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch { }
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function CenterGet([string]$p) { Invoke-RestMethod -Uri "$CenterBaseUrl$p" -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 60 }

W ("站点：{0}" -f $SiteUrl)
W ("目录：{0}" -f $FolderServerRelativeUrl)
W ""
W "  SP 端文件名（用户看到的）        | 扩展名 | SP 端大小 | 归档项文件名 | 只读打开 Content-Type | 归档存储 blob"
W "  ------------------------------- | ------ | --------- | ------------ | --------------------- | --------------"

try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.OpenWeb()
    try {
        $folder = $web.GetFolder($FolderServerRelativeUrl)
        if (-not $folder.Exists) { W ("目录不存在：{0}" -f $FolderServerRelativeUrl) }
        else {
            foreach ($f in $folder.Files) {
                $rel = $f.ServerRelativeUrl
                $bytes = $null
                try { $bytes = $f.OpenBinary() } catch { }
                $isPlaceholder = $false; $archiveId = ''
                if ($bytes -and $bytes.Length -lt 4096) {
                    $txt = [Text.Encoding]::UTF8.GetString($bytes)
                    if ($txt.StartsWith('[SPS-ARCHIVED-V1]')) {
                        $isPlaceholder = $true
                        foreach ($line in ($txt -split "`r?`n")) {
                            if ($line.StartsWith('ArchiveId=')) { $archiveId = $line.Substring(10).Trim() }
                        }
                    }
                }
                $itemName = ''; $ctype = ''; $blob = ''
                if ($isPlaceholder -and $archiveId) {
                    try {
                        $it = CenterGet ("/api/archive/items/" + [uri]::EscapeDataString($archiveId))
                        $itemName = $it.fileName
                        $h = New-Object System.Net.Http.HttpClientHandler
                        $h.UseProxy = $false; $h.UseDefaultCredentials = $true
                        $hc = New-Object System.Net.Http.HttpClient($h)
                        try {
                            $u = "$CenterBaseUrl/api/archive/open/$([uri]::EscapeDataString($archiveId))/$([uri]::EscapeDataString($itemName))"
                            $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Head, $u)
                            [void]$req.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
                            $resp = $hc.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
                            if ($resp.Content.Headers.ContentType) { $ctype = $resp.Content.Headers.ContentType.ToString() }
                        } finally { $hc.Dispose(); $h.Dispose() }
                        $p = Get-ChildItem -LiteralPath $ArchiveRoot -Recurse -File -ErrorAction SilentlyContinue |
                            Where-Object { $_.BaseName -eq $archiveId } | Select-Object -First 1
                        if ($p) { $blob = $p.FullName }
                    } catch { W ("    （归档项查询失败：" + $_.Exception.Message + "）") }
                }
                $fn = $f.Name
                $ext = [IO.Path]::GetExtension($fn)
                W ("  {0,-31} | {1,-6} | {2,9} | {3,-12} | {4,-21} | {5}" -f
                    $fn, $(if ($ext) { $ext } else { '（无）' }), $f.Length,
                    $(if ($itemName) { $itemName } else { $(if ($isPlaceholder) { '?' } else { '（未归档）' }) }),
                    $(if ($ctype) { $ctype } else { $(if ($isPlaceholder) { '?' } else { '-' }) }),
                    $(if ($blob) { Split-Path -Leaf $blob } else { $(if ($isPlaceholder) { '?' } else { '-' }) }))
            }
        }
    } finally { $web.Dispose() }
} finally { $site.Dispose() }
W 'verify-placeholder-names-done'
