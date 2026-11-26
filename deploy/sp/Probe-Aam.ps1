<#
.SYNOPSIS
列出 Web 应用与备用访问映射（AAM），用于确认"用 IP 访问"时 SP 对象模型能否解析到站点。
#>
[CmdletBinding()]
param([string]$LogPath = 'C:\SharePointMonitoring\tools\aam.log')
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try {
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop } catch { W ('snapin: ' + $_.Exception.Message) }
    foreach ($wa in Get-SPWebApplication) {
        W ("WebApp: " + $wa.Url + "  (Name=" + $wa.Name + ")")
        foreach ($aam in Get-SPAlternateURL -WebApplication $wa) { W ("   AAM: " + $aam.IncomingUrl + "  zone=" + $aam.Zone) }
    }
    W '--- SPSite 解析测试 ---'
    foreach ($u in @('http://win-0hcos5to4j1', 'http://192.0.2.3')) {
        try { $s = New-Object Microsoft.SharePoint.SPSite($u); W ("   SPSite(" + $u + ") OK -> " + $s.Url + " | Id=" + $s.ID); $s.Dispose() }
        catch { W ("   SPSite(" + $u + ") 失败：" + $_.Exception.Message) }
    }
} catch { W ('异常: ' + $_.Exception.Message) }
W 'aam-done'
