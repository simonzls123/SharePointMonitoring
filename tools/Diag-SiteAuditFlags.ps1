<#
.SYNOPSIS
查看指定网站集的审计开关（AuditFlags）——决定"访问过/近 N 天访问"这类归档条件有没有数据源。
#>
[CmdletBinding()]
param(
    [string[]]$SiteUrls = @('http://win-0hcos5to4j1/sites/ArchTest01'),
    [int]$SinceMinutes = 2880,
    [string]$EventFilter = '',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-site-audit-flags.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 网站集审计开关 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
# 计划任务包装脚本按空格拆参数、逗号会原样传进来 → 这里统一拆开（同其它工具的做法）
$siteList = @()
foreach ($part in $SiteUrls) { foreach ($p in ([string]$part -split '[,;|]')) { $v = $p.Trim(); if ($v) { $siteList += $v } } }
foreach ($u in ($siteList | Select-Object -Unique)) {
    W ("=== " + $u)
    try {
        $s = Get-SPSite -Identity $u -ErrorAction Stop
        W ("  Audit.AuditFlags = " + $s.Audit.AuditFlags)
        W ("  是否含 View      = " + ($s.Audit.AuditFlags.ToString() -match 'View'))
        W ("  trimming 保留天数 = " + $s.Audit.TrimAuditLog + " / " + $s.Audit.AuditLogTrimmingRetention)
        try {
            $q = New-Object Microsoft.SharePoint.SPAuditQuery($s)
            $q.SetRangeStart((Get-Date).AddMinutes(-[Math]::Abs($SinceMinutes)))
            $q.SetRangeEnd((Get-Date).AddMinutes(1))
            $entries = $s.Audit.GetEntries($q)
            $byType = @{}
            $recent = @()
            foreach ($e in $entries) {
                $k = $e.Event.ToString()
                if ($byType.ContainsKey($k)) { $byType[$k]++ } else { $byType[$k] = 1 }
                if ($EventFilter -and $k -ne $EventFilter) { continue }
                $recent += [pscustomobject]@{ At = $e.Occurred; Event = $k; User = $e.UserLogin; Doc = $e.DocLocation }
            }
            W ("  最近 " + $SinceMinutes + " 分钟审计条目 = " + @($entries).Count)
            foreach ($k in ($byType.Keys | Sort-Object)) { W ("      " + $k + " × " + $byType[$k]) }
            if ($EventFilter) {
                W ("  —— " + $EventFilter + " 明细（最近 15 条） ——")
                foreach ($r in ($recent | Sort-Object At -Descending | Select-Object -First 15)) {
                    W ('      {0:yyyy-MM-dd HH:mm:ss} {1} {2}' -f $r.At, $r.User, $r.Doc)
                }
            }
        } catch { W ("  读审计明细失败: " + $_.Exception.Message) }
        $s.Dispose()
    } catch { W ("  读取失败: " + $_.Exception.Message) }
}
W "diag-site-audit-flags-done"
