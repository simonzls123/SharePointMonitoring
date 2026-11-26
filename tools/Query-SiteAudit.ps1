<#
.SYNOPSIS
直接查 SharePoint 站点集审计日志（SPAuditQuery），确认“审计到底有没有记、记了多少”。

.DESCRIPTION
用于区分两种失败：站点集没开审计 / 开了但采集窗口或时间转换有问题。
只读，输出 C:\SharePointMonitoring\tools\query-siteaudit.log。
#>
[CmdletBinding()]
param(
    [string[]]$SiteUrls = @('http://win-0hcos5to4j1/sites/ArchTest01'),
    [int]$LookbackHours = 6,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\query-siteaudit.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# 站点审计查询 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }

foreach ($url in $SiteUrls) {
    W ("=== {0} ===" -f $url)
    try {
        $site = New-Object Microsoft.SharePoint.SPSite($url)
        W ("AuditFlags = {0}" -f $site.Audit.AuditFlags)
        $q = New-Object Microsoft.SharePoint.SPAuditQuery($site)
        $q.SetRangeStart((Get-Date).AddHours(-1 * $LookbackHours))
        $entries = $site.Audit.GetEntries($q)
        W ("近 {0} 小时审计条目数 = {1}" -f $LookbackHours, $entries.Count)
        $i = 0
        foreach ($e in $entries) {
            if ($i -ge 15) { break }
            W ("  {0:yyyy-MM-dd HH:mm:ss}  {1}  {2}  {3}" -f $e.Occurred, $e.Event, $e.UserLoginName, $e.DocLocation)
            $i++
        }
        $site.Dispose()
    } catch {
        W ("查询失败: " + $_.Exception.Message)
    }
}
W "query-siteaudit-done"
