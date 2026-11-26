<#
.SYNOPSIS
摸清 Web 应用 AAM 的**真实**入站地址，并逐个验证 SPSite 能否打开（SOM 口径，归档 Agent 就用它）。

.DESCRIPTION
为什么不只看 Get-SPAlternateURL：AAM 对象上 `IncomingUrl` 才是"用户/Agent 打进来的地址"，
`PublicUrl` 会按默认区域反算（同一区域多条 AAM 时会全都显示成同一个 URL），
现场核对时看到"三条一模一样的 AAM"就是踩了这个坑。

本脚本只读：
  1) 列全部 Web 应用 + 入站 AAM（IncomingUrl / PublicUrl / Zone 三列都打出来）；
  2) 对给定的一组 URL 逐个 `new SPSite(url)`，打印成功/失败原因
     （归档 Agent 的归档、还原、占位写入都是这条路径，失败则该 URL 不可用）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath deploy\sp\Probe-AamTruth.ps1 -RemoteHost WIN-BTK47LMFDFJ `
    -LogFile C:\SharePointMonitoring\tools\aam-truth.log -LogDoneMarker aam-truth-done
#>
[CmdletBinding()]
param(
    [string]$SitePath = '/sites/CodexArchive',
    [string[]]$CandidateUrls = @(),
    [string]$LogPath = 'C:\SharePointMonitoring\tools\aam-truth.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# AAM 真实状态 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue

$urls = New-Object System.Collections.Generic.List[string]
foreach ($wa in Get-SPWebApplication) {
    W ''
    W ("WebApp: " + $wa.Url + "   名称=" + $wa.Name)
    foreach ($a in Get-SPAlternateURL -WebApplication $wa) {
        W ("   IncomingUrl={0,-46} PublicUrl={1,-46} zone={2}" -f $a.IncomingUrl, $a.PublicUrl, $a.Zone)
        if ($a.IncomingUrl -and -not $urls.Contains($a.IncomingUrl.TrimEnd('/'))) { $urls.Add($a.IncomingUrl.TrimEnd('/')) }
    }
    if (-not $urls.Contains($wa.Url.TrimEnd('/'))) { $urls.Add($wa.Url.TrimEnd('/')) }
    try {
        foreach ($ip in (Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop | Where-Object { $_.IPAddress -ne '127.0.0.1' })) {
            $u = 'http://' + $ip.IPAddress
            if (-not $urls.Contains($u)) { $urls.Add($u) }
        }
    } catch { }
    $u = 'http://' + $env:COMPUTERNAME.ToLowerInvariant()
    if (-not $urls.Contains($u)) { $urls.Add($u) }
}
foreach ($c in $CandidateUrls) { foreach ($p in ([string]$c -split '[,;|]')) { $v = $p.Trim().TrimEnd('/'); if ($v -and -not $urls.Contains($v)) { $urls.Add($v) } } }

W ''
W ("== SPSite 打开测试（站点路径 " + $SitePath + "；归档 Agent 的 SOM 口径）==")
foreach ($base in $urls) {
    $full = $base + $SitePath
    try {
        $s = New-Object Microsoft.SharePoint.SPSite($full)
        try {
            $w = $s.OpenWeb()
            try {
                W ("  OK    {0,-58} 标题={1} 列表数={2}" -f $full, $w.Title, $w.Lists.Count)
            } finally { $w.Dispose() }
        } finally { $s.Dispose() }
    } catch {
        W ("  FAIL  {0,-58} {1}" -f $full, $_.Exception.Message)
    }
}
W 'aam-truth-done'
