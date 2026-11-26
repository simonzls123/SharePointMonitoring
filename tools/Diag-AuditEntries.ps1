# 诊断：直接读 SPAuditQuery，打印最近条目（Event/User/DocLocation），用于核对审计源过滤规则。ASCII-only。
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [int]$Minutes = 60,
    [int]$MaxRows = 20,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-audit.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }
try {
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    W ("AuditFlags = " + $site.Audit.AuditFlags)
    $q = New-Object Microsoft.SharePoint.SPAuditQuery($site)
    $q.SetRangeStart((Get-Date).AddMinutes(-$Minutes))
    $q.SetRangeEnd((Get-Date).AddMinutes(1))
    $entries = $site.Audit.GetEntries($q)
    $n = 0
    foreach ($e in $entries) {
        if ($n++ -ge $MaxRows) { break }
        $login = ''
        try { $login = $site.RootWeb.AllUsers.GetByID($e.UserId).LoginName } catch { $login = '(unknown)' }
        W ("  {0} | {1} | {2} | {3}" -f $e.Occurred.ToString('HH:mm:ss'), $e.Event, $login, $e.DocLocation)
    }
    W ("共 " + $n + " 条")
    $site.Dispose()
} catch { W ("读取审计失败：" + $_.Exception.Message) }
W 'done'
