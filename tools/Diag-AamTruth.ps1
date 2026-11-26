<#
.SYNOPSIS
只读：把 Web 应用的真实 URL/AAM 情况打印清楚，并逐个用 Get-SPSite 探测哪些 URL 真的可用。

.DESCRIPTION
背景（2026-09-22）：VM 改 IP 后，配置库里到处还是老地址（http://192.0.2.1），
而 SPSite/Get-SPSite 按 URL 定位 Web 应用 —— 老地址一旦不在 AAM 里，
报"找不到位于 … 的 Web 应用程序"，归档 Agent 的 SOM 复核/归档/还原全部失效。
本脚本回答："现在到底哪些 URL 能用？"
#>
[CmdletBinding()]
param(
    [string]$SitePath = '/sites/CodexArchive',
    [string]$Candidates = 'http://192.0.2.1,http://192.0.2.4,http://192.0.2.25',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-aam-truth.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# diag aam truth " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

$wa = $null; $site = $null
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction Stop
    $wa = Get-SPWebApplication | Select-Object -First 1
    W ('Web 应用 Url = ' + $wa.Url)

    W ''
    W '== 该 Web 应用的 AAM（$wa.AlternateUrls） =='
    foreach ($a in $wa.AlternateUrls) {
        W ('  {0,-42} zone={1}' -f ([string]$a.PublicUrl), $a.UrlZone)
    }

    W ''
    W '== 全量 Get-SPAlternateURL =='
    foreach ($a in (Get-SPAlternateURL)) {
        W ('  {0,-42} zone={1}' -f ([string]$a.PublicUrl), $a.Zone)
    }

    W ''
    W ('== Get-SPSite 探测（' + $SitePath + '） ==')
    foreach ($c in ($Candidates -split '[,;|]')) {
        $u = $c.Trim().TrimEnd('/')
        if ([string]::IsNullOrWhiteSpace($u)) { continue }
        $full = $u + $SitePath
        try {
            $site = Get-SPSite $full -ErrorAction Stop
            W ('  OK   ' + $full + '  ->  ' + $site.Url)
            $site.Dispose(); $site = $null
        } catch { W ('  FAIL ' + $full + '  ->  ' + $_.Exception.Message) }
    }
} catch {
    W ('异常: ' + $_.Exception.Message)
    W ('  行 ' + $_.InvocationInfo.ScriptLineNumber)
} finally {
    if ($site) { try { $site.Dispose() } catch { } }
}
W 'diag-aam-truth-done'
