<#
.SYNOPSIS
Query SharePoint site-collection audit log directly (SPAuditQuery) - ASCII only.

.DESCRIPTION
The scheduled-task transport runs Windows PowerShell 5.1; scripts with non-ASCII
characters have failed to execute there (see docs), so this probe is ASCII-only.
It answers: is auditing enabled, and how many entries exist in the lookback window.
#>
[CmdletBinding()]
param(
    [string[]]$SiteUrls = @('http://win-0hcos5to4j1/sites/ArchTest01'),
    [int]$LookbackHours = 24,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\query-siteaudit.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# site audit probe " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }

foreach ($url in $SiteUrls) {
    W ("=== " + $url + " ===")
    try {
        $site = New-Object Microsoft.SharePoint.SPSite($url)
        W ("AuditFlags = " + $site.Audit.AuditFlags)
        W ("CurrentUser = " + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)
        $q = New-Object Microsoft.SharePoint.SPAuditQuery($site)
        $q.SetRangeStart((Get-Date).AddHours(-1 * $LookbackHours))
        $entries = $site.Audit.GetEntries($q)
        W ("entries in last " + $LookbackHours + "h = " + $entries.Count)
        $i = 0
        foreach ($e in $entries) {
            if ($i -ge 10) { break }
            W ("  " + $e.Occurred.ToString('yyyy-MM-dd HH:mm:ss') + "  " + $e.Event + "  " + $e.UserLoginName + "  " + $e.DocLocation)
            $i++
        }
        $site.Dispose()
    } catch {
        W ("query failed: " + $_.Exception.Message)
    }
}
W "query-siteaudit-done"
