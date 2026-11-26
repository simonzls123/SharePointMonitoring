<#
.SYNOPSIS
全站点生产级 FastScan 验收（只读，PRD v3 R4/R5 + §6 生产规模）。

.DESCRIPTION
对内容库中**全部**网站集（根 Web）执行 FastScan：
  1) SQL 层统计每站点过滤后行数（生产规模：实测 48 站点 / 622,833 行，最大单站点 358,306 行）；
  2) 对行数 ≤ MaxFilterRows 的站点，按行读取并用 Archive.Core 的真实判定逻辑过滤（C# 覆盖）；
     超大站点按 MaxFilterRows 截断采样（真实流式实现由 Agent 侧 SqlFastScanSource 承担，见 PRD §5.3）；
  3) 重复 Rounds 轮，断言每站点 (rows,files,candidates) 完全一致。

.NOTES
- 只读：仅 SELECT；口令来自环境变量 ARCHIVE_SQL_PASSWORD。
- 用法：$env:ARCHIVE_SQL_PASSWORD='...'; & .\tools\accept-fastscan-all-sites.ps1 -Rounds 3
#>
[CmdletBinding()]
param(
    [string]$SqlServer = $(if ($env:ARCHIVE_SQL_SERVER) { $env:ARCHIVE_SQL_SERVER } else { '192.0.2.6' }),
    [string]$ContentDb = $(if ($env:ARCHIVE_CONTENT_DB) { $env:ARCHIVE_CONTENT_DB } else { 'WSS_Content_IncSyncSim' }),
    [string]$SqlUser = $(if ($env:ARCHIVE_SQL_USER) { $env:ARCHIVE_SQL_USER } else { 'sa' }),
    [int]$Rounds = 3,
    [int]$MaxFilterRows = 8000,
    # 必须给至少一个"积极条件"，否则按设计不产生候选（禁止无差别全选）
    [int]$MinFileSizeMb = 1,
    [int]$MaxFileSizeMb = 0,
    [int]$TimeoutSeconds = 600,
    [string]$CsvPath = ''
)

$ErrorActionPreference = 'Stop'
$password = $env:ARCHIVE_SQL_PASSWORD
if ([string]::IsNullOrWhiteSpace($password)) { throw '缺少环境变量 ARCHIVE_SQL_PASSWORD' }

$coreDll = Join-Path $PSScriptRoot '..\src\Archive.Core\bin\Debug\netstandard2.0\Archive.Core.dll'
if (-not (Test-Path $coreDll)) { throw "未找到 Archive.Core.dll（先构建解决方案）：$coreDll" }
Add-Type -Path $coreDll
Add-Type -AssemblyName System.Data | Out-Null

$connStr = "Server=$SqlServer;Database=$ContentDb;User Id=$SqlUser;Password=$password;TrustServerCertificate=True;Encrypt=True;Connect Timeout=15"
function New-Conn { New-Object System.Data.SqlClient.SqlConnection $connStr }
function Add-Param($cmd, $name, $value) { $p = $cmd.CreateParameter(); $p.ParameterName = $name; $p.Value = $value; [void]$cmd.Parameters.Add($p) }

$moverFilter = @"
  AND a.DirName NOT LIKE '%/Forms' AND a.ListId IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM dbo.Lists l WITH(NOLOCK)
                  WHERE l.tp_ID = a.ListId AND (l.tp_Flags & 0x0000000000000100) <> 0)
  AND a.DirName NOT LIKE '%/[_]%' AND a.DirName NOT LIKE '[_]%' AND a.DirName NOT LIKE '%/[F]orms'
  AND a.LeafName NOT LIKE '~$%' AND a.LeafName NOT LIKE '%[.]tmp'
"@

# ---- 1) 全部站点 + 生产规模行数 ----
$conn = New-Conn; $conn.Open()
$sites = @()
$cmd = $conn.CreateCommand(); $cmd.CommandTimeout = $TimeoutSeconds
$cmd.CommandText = @"
SELECT w.FullUrl AS RootPath, w.SiteId, w.Id AS RootWebId,
       (SELECT COUNT_BIG(*) FROM dbo.AllDocs a WITH(NOLOCK)
         WHERE a.WebId=w.Id AND a.DeleteTransactionId=0x AND a.Level=1 $moverFilter) AS RowsAll,
       (SELECT COUNT_BIG(*) FROM dbo.AllDocs a WITH(NOLOCK)
         WHERE a.WebId=w.Id AND a.DeleteTransactionId=0x AND a.Level=1 AND a.Type=0 $moverFilter) AS FilesAll
FROM dbo.Webs w WITH(NOLOCK)
WHERE w.ParentWebId IS NULL AND w.DeleteTransactionId = 0x AND w.FullUrl IS NOT NULL
ORDER BY w.FullUrl
"@
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$rd = $cmd.ExecuteReader()
while ($rd.Read()) {
    $sites += [pscustomobject]@{
        RootPath = [string]$rd['RootPath']; SiteUrl = 'http://' + $ContentDb + '/' + [string]$rd['RootPath']
        SiteId = $rd['SiteId']; RootWebId = $rd['RootWebId']
        RowsAll = [int64]$rd['RowsAll']; FilesAll = [int64]$rd['FilesAll']
    }
}
$rd.Close(); $sw.Stop()
$totalRows = ($sites | Measure-Object -Property RowsAll -Sum).Sum
$totalFiles = ($sites | Measure-Object -Property FilesAll -Sum).Sum
Write-Host ("生产规模：站点={0}  FastScan 行数={1}  文件数={2}  首次统计耗时 {3} ms" -f $sites.Count, $totalRows, $totalFiles, $sw.ElapsedMilliseconds)
Write-Host ("  最大站点：{0}" -f (($sites | Sort-Object RowsAll -Descending | Select-Object -First 3 | ForEach-Object { "$($_.RootPath)=$($_.RowsAll)" }) -join ' , '))

# ---- 2) 每轮：逐站点流式读取 + C# 判定 ----
$roundSignatures = @()
$perSite = @{}
foreach ($i in 1..$Rounds) {
    $roundSig = New-Object System.Collections.Generic.List[string]
    $roundRows = 0; $roundCand = 0; $roundMs = 0
    foreach ($s in $sites) {
        $rootNext = [Archive.Core.Scan.FastScanSql]::NextPrefix($s.RootPath)
        $limit = [Math]::Min([int64]$MaxFilterRows, $s.RowsAll)
        $rows = New-Object 'System.Collections.Generic.List[Archive.Core.Scan.FastScanRow]'
        $sw2 = [System.Diagnostics.Stopwatch]::StartNew()
        $cmd2 = $conn.CreateCommand(); $cmd2.CommandText = [Archive.Core.Scan.FastScanSql]::Text; $cmd2.CommandTimeout = $TimeoutSeconds
        Add-Param $cmd2 '@SiteId' $s.SiteId; Add-Param $cmd2 '@WebId' $s.RootWebId
        Add-Param $cmd2 '@Root' $s.RootPath; Add-Param $cmd2 '@RootNext' $rootNext
        $rd2 = $cmd2.ExecuteReader()
        while ($rd2.Read() -and $rows.Count -lt $limit) {
            $row = New-Object Archive.Core.Scan.FastScanRow
            $row.DirName = if ($rd2.IsDBNull(0)) { $null } else { $rd2.GetString(0) }
            $row.LeafName = if ($rd2.IsDBNull(1)) { $null } else { $rd2.GetString(1) }
            $row.Type = [int]$rd2.GetValue(2)
            $row.ModifiedUtc = if ($rd2.IsDBNull(3)) { $null } else { [datetime]$rd2.GetValue(3) }
            $row.Length = if ($rd2.IsDBNull(4)) { 0 } else { [int64]$rd2.GetValue(4) }
            $row.CreatedUtc = if ($rd2.IsDBNull(6)) { $null } else { [datetime]$rd2.GetValue(6) }
            $rows.Add($row)
        }
        $rd2.Close(); $sw2.Stop(); $roundMs += $sw2.ElapsedMilliseconds

        $spec = New-Object Archive.Core.Models.ArchivePolicySpec
        $spec.ScopeSiteUrl = $s.SiteUrl
        $spec.FolderServerRelativeUrl = '/' + $s.RootPath
        $spec.MinFileSizeBytes = $MinFileSizeMb * 1MB
        $spec.MaxFileSizeBytes = $MaxFileSizeMb * 1MB
        $spec.ExcludeProtected = $true; $spec.ExcludeSystemPaths = $true; $spec.RecentModifyGuardDays = 0
        $hits = [Archive.Core.Scan.FastScanMatcher]::Filter($s.SiteUrl, $s.RootWebId, $rows, $spec, (Get-Date).ToUniversalTime())
        $files = @($rows | Where-Object { $_.Type -eq 0 }).Count
        $roundRows += $rows.Count; $roundCand += $hits.Count
        $roundSig.Add(("{0}|{1}|{2}|{3}" -f $s.RootPath, $rows.Count, $files, $hits.Count))
        if (-not $perSite.ContainsKey($s.RootPath)) { $perSite[$s.RootPath] = @() }
        $perSite[$s.RootPath] += (("{0}|{1}|{2}" -f $rows.Count, $files, $hits.Count))
    }
    $roundSignatures += ($roundSig -join ';')
    Write-Host ("第 {0} 轮：读取行={1}（上限/站 {2}）候选={3} 过滤耗时={4} ms" -f $i, $roundRows, $MaxFilterRows, $roundCand, $roundMs)
}

# ---- 3) 断言：每站点三轮结果一致 ----
$unstable = @()
foreach ($k in $perSite.Keys) { if (($perSite[$k] | Select-Object -Unique).Count -ne 1) { $unstable += $k } }
if ($unstable.Count -gt 0) { Write-Host ("不稳定站点：{0}" -f ($unstable -join ' , ')) -ForegroundColor Red; exit 1 }

Write-Host ("验收通过：{0} 站点 × {1} 轮结果一致（站点总数 {2}，全库行数 {3}）" -f $sites.Count, $Rounds, $sites.Count, $totalRows) -ForegroundColor Green

if ($CsvPath) {
    $sites | Select-Object RootPath, RowsAll, FilesAll | Export-Csv -LiteralPath $CsvPath -NoTypeInformation -Encoding UTF8
    Write-Host "明细已写入 $CsvPath"
}
$conn.Close()
