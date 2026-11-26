<#
.SYNOPSIS
查看"归档占位文件"到底长什么样（服务器端真实字节），并打印可读的占位清单。

.DESCRIPTION
归档后源文件被替换成同名占位（ReadOnlyProxy 模式）：文件内容是一段可读清单（`[SPS-ARCHIVED-V1]` + 各字段），
而**用户经由 SP 页面/WebDAV 打开时读到的是归档真实内容**（由 WFE 的 OnlineOpen 模块代理，不读这段清单）。
本脚本用 SOM 直接读服务器端字节，把这段清单打印出来（排障/验收取证用）。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [Parameter(Mandatory = $true)][string]$ServerRelativeUrl,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\show-placeholder.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('加载管理单元失败：' + $_.Exception.Message) }
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.OpenWeb()
    try {
        $f = $web.GetFile($ServerRelativeUrl)
        if (-not $f.Exists) { W ("文件不存在：{0}" -f $ServerRelativeUrl); }
        else {
            $bytes = $f.OpenBinary()
            W ("路径：{0}" -f $ServerRelativeUrl)
            W ("服务器端实际大小：{0} 字节（归档前是原文件大小；占位就是这段清单）" -f $bytes.Length)
            W ("最后修改：{0:yyyy-MM-dd HH:mm:ss}（归档时刻）" -f $f.TimeLastModified)
            W ("SP 文件属性：Length={0} 属性={1}" -f $f.Length, $f.Item.Properties["vti_metainfos"])
            W "----- 占位文件内容（原文）-----"
            $text = [Text.Encoding]::UTF8.GetString($bytes)
            foreach ($line in ($text -split "`r?`n")) { W ("  " + $line) }
            W "----- 解析 -----"
            foreach ($line in ($text -split "`r?`n")) {
                $i = $line.IndexOf('='); if ($i -le 0) { continue }
                W ("  {0,-14} = {1}" -f $line.Substring(0, $i), $line.Substring($i + 1))
            }
            # 用户视角：经 HTTP 读到的应当**不是**这段清单，而是归档真实内容
            try {
                $wc = New-Object System.Net.WebClient
                $wc.UseDefaultCredentials = $true
                $bytes2 = $wc.DownloadData(($SiteUrl.TrimEnd('/') + $ServerRelativeUrl))
                $sha = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes2)) -Algorithm SHA256).Hash.ToLowerInvariant()
                W ("用户视角（HTTP GET，带 Windows 身份）：{0} 字节，SHA256={1}" -f $bytes2.Length, $sha)
                W ("  → {0}" -f $(if ($bytes2.Length -eq $bytes.Length) { '与服务器端占位相同（说明只读代理没生效）' } else { '返回的是归档真实内容（只读代理生效）' }))
            } catch { W ("HTTP GET 校验失败：" + $_.Exception.Message) }
        }
    } finally { $web.Dispose() }
} finally { $site.Dispose() }
W 'show-placeholder-done'
