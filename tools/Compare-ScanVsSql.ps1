<#
.SYNOPSIS
把"扫描候选集合"与"内容库直查集合"做集合差，定位候选数与 SQL 期望值不一致的原因。
.NOTES
在两个库各开一个连接，把集合读进内存后做差集（避免跨库权限/OPENROWSET 问题）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$RunId,
    [string]$MonConn = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=archive_center;Password=REDACTED;TrustServerCertificate=True;Encrypt=True',
    [string]$ContentConn = 'Server=192.0.2.6;Database=WSS_Content_IncSyncSim;User Id=archive_ro;Password=REDACTED;TrustServerCertificate=True;Encrypt=True',
    [int]$MinBytes = 5242880,
    [int]$MaxBytes = 12582912,
    [string]$OutPath = 'C:\SharePointMonitoring\tools\scan-diff.txt'
)
$ErrorActionPreference = 'Stop'
function Read-Paths([string]$cs, [string]$sql, [string]$col) {
    $c = New-Object System.Data.SqlClient.SqlConnection $cs
    $c.Open()
    try {
        $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 900
        $rd = $cmd.ExecuteReader()
        $list = New-Object System.Collections.Generic.List[object]
        while ($rd.Read()) {
            $list.Add([pscustomobject]@{ path = [string]$rd.GetValue(0); size = [int64]$rd.GetValue(1) })
        }
        $rd.Close()
        return $list
    } finally { $c.Close() }
}
$cand = Read-Paths $MonConn "SELECT dir_name + N'/' + leaf_name AS p, file_length FROM archive_scan_item WHERE run_id='$RunId'" 'p'
$gt = Read-Paths $ContentConn @"
SELECT DirName + N'/' + LeafName AS p, Size FROM AllDocs WITH(NOLOCK)
WHERE DeleteTransactionId=0x AND [Level]=1 AND [Type]=0
  AND SiteId=(SELECT SiteId FROM Webs WITH(NOLOCK) WHERE FullUrl='sites/IncSyncTgtSite' AND ParentWebId IS NULL)
  AND Size>=$MinBytes AND Size<=$MaxBytes AND DirName NOT LIKE '%/Forms'
"@ 'p'
$gtMap = @{}; foreach ($g in $gt) { $gtMap[$g.path] = $g.size }
$candMap = @{}; foreach ($c in $cand) { $candMap[$c.path] = $c.size }
$extra = @(); $missing = @(); $sizeMismatch = @()
foreach ($c in $cand) {
    if (-not $gtMap.ContainsKey($c.path)) { $extra += $c }
    elseif ($gtMap[$c.path] -ne $c.size) { $sizeMismatch += $c }
}
foreach ($g in $gt) { if (-not $candMap.ContainsKey($g.path)) { $missing += $g } }
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("run=$RunId candidates=$($cand.Count) groundTruth=$($gt.Count) extra=$($extra.Count) missing=$($missing.Count) sizeMismatch=$($sizeMismatch.Count)")
$lines.Add('--- extra (candidate 有、SQL 无) 最多 40 ---')
foreach ($e in ($extra | Select-Object -First 40)) { $lines.Add(("{0}`t{1}" -f $e.size, $e.path)) }
$lines.Add('--- missing (SQL 有、candidate 无) 最多 40 ---')
foreach ($m in ($missing | Select-Object -First 40)) { $lines.Add(("{0}`t{1}" -f $m.size, $m.path)) }
$lines.Add('--- sizeMismatch 最多 40 ---')
foreach ($s in ($sizeMismatch | Select-Object -First 40)) { $lines.Add(("{0}`t{1}" -f $s.size, $s.path)) }
$lines | ForEach-Object { Write-Host $_ }
if ($OutPath) { $lines | Set-Content -LiteralPath $OutPath -Encoding UTF8 }
