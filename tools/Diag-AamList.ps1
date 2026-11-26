<#
.SYNOPSIS
只读：把 AAM 以 JSON 原样吐出（避免控制台格式化误导），并给出 Web 应用 Url / 区域。

.DESCRIPTION
现场教训：`Get-SPAlternateURL` 遍历时用 `-f $a.PublicUrl` 打印，几行会显示成同一个 URL，
看起来像"AAM 被顶掉了"，实际可能只是格式化问题。这里改成 JSON 原样输出。
#>
[CmdletBinding()]
param(
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-aam-list.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# diag aam list " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop
    $rows = @(Get-SPAlternateURL | ForEach-Object {
        [pscustomobject]@{ PublicUrl = "$($_.PublicUrl)"; Zone = "$($_.Zone)"; Type = "$($_.Type)"; UrlZone = "$($_.UrlZone)" }
    })
    W ('AAM 行数 = ' + $rows.Count)
    W ($rows | ConvertTo-Json -Depth 4)
    W ''
    foreach ($wa in Get-SPWebApplication) {
        W ('Web 应用: ' + $wa.Url)
        W ('  区域: ' + (($wa.Zones | ForEach-Object { "$_" }) -join ', '))
        W ('  AAM 数: ' + @($wa.AlternateUrls).Count)
        foreach ($a in $wa.AlternateUrls) {
            W ('    ' + "$($a.PublicUrl)" + '  zone=' + "$($a.UrlZone)")
        }
    }
} catch {
    W ('异常: ' + $_.Exception.Message)
}
W 'diag-aam-list-done'
