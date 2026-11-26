<#
.SYNOPSIS
用 SPAuditQuery 直接看指定网站集最近 N 分钟的审计条目（按事件类型计数 + 抽样），
用于判断"Agent 采不到"到底是 SP 没记、还是采集链路丢了。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [int]$Minutes = 30,
    [int]$MaxRows = 2000,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-site-audit-recent.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 网站集最近审计 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
try {
    $site = Get-SPSite -Identity $SiteUrl -ErrorAction Stop
    $flags = [int]$site.Audit.AuditFlags
    W ("AuditFlags = {0}（十六进制 0x{1:X}）；View 位(1) = {2}；Update 位(2) = {3}" -f $flags, $flags, ($flags -band 1), ($flags -band 2))
    $since = (Get-Date).AddMinutes(-$Minutes)
    $q = New-Object Microsoft.SharePoint.SPAuditQuery($site)
    $q.RowLimit = $MaxRows
    # 注意：SPAuditQuery 没有 Ascending 属性（第一版写成 $q.Ascending=$false 直接抛"找不到属性"）
    $col = $site.Audit.GetEntries($q)
    W ("查询区间 = 最近 {0} 分钟（{1:HH:mm} 起）；返回条目 = {2}" -f $Minutes, $since, $col.Count)
    $recent = @()
    foreach ($e in $col) { if ($e.Occurred -ge $since) { $recent += $e } }
    W ("其中 {0:HH:mm} 之后的 = {1} 条" -f $since, $recent.Count)
    $recent | Group-Object Event | Sort-Object Count -Descending | Select-Object -First 10 | ForEach-Object { W ("  {0,-28} {1}" -f $_.Name, $_.Count) }
    W "  抽样（最近 8 条）："
    $recent | Select-Object -First 8 | ForEach-Object { W ("    {0:HH:mm:ss} {1,-22} {2,-24} {3}" -f $_.Occurred, $_.Event, $_.UserLogin, $_.DocLocation) }
    $site.Dispose()
} catch { W ("失败: " + $_.Exception.Message) }
W "diag-site-audit-recent-done"
