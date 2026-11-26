<#
.SYNOPSIS
FastScan 真实环境验收（只读，PRD v3 R4/R5）。

.DESCRIPTION
用 Archive.Core 里"出厂"的 FastScan SQL 与判定逻辑，对指定生产/测试内容库站点执行
  配置库解析（dbo.SiteMap + dbo.Objects） → 内容库定位（dbo.Sites） → AllDocs 扫描 → 策略判定
全链路，重复 N 轮并输出统计，用于验证：
  1) SOM-free 解析可用；2) 扫描 SQL 在真实内容库上可跑且结果稳定；
  3) 系统路径/结构性网页硬排除生效（最终候选 < 文件总数）。

.NOTES
- 只读：仅执行 SELECT，不写任何表、不加锁提示之外的任何对象。
- 口令从环境变量 ARCHIVE_SQL_PASSWORD 读取，不写入脚本/仓库。
- 用法示例（本地）：$env:ARCHIVE_SQL_PASSWORD='...'; pwsh -File tools/accept-fastscan-real.ps1 -SiteUrl 'http://sp2019/sites/IncSyncSrcSite'
#>
[CmdletBinding()]
param(
    [string]$SqlServer = $(if ($env:ARCHIVE_SQL_SERVER) { $env:ARCHIVE_SQL_SERVER } else { '192.0.2.6' }),
    [string]$ConfigDb = $(if ($env:ARCHIVE_CONFIG_DB) { $env:ARCHIVE_CONFIG_DB } else { 'SharePoint_Config_2016_1' }),
    [string]$SiteUrl = 'http://sp2019/sites/IncSyncSrcSite',
    [string[]]$SiteUrls = @(),
    [string]$SqlUser = $(if ($env:ARCHIVE_SQL_USER) { $env:ARCHIVE_SQL_USER } else { 'sa' }),
    [int]$Rounds = 3,
    [int]$LastModifiedDays = 0,
    [int]$MinFileSizeMb = 0
)

$ErrorActionPreference = 'Stop'
$password = $env:ARCHIVE_SQL_PASSWORD
if ([string]::IsNullOrWhiteSpace($password)) { throw '缺少环境变量 ARCHIVE_SQL_PASSWORD（脚本不保存口令）' }

$coreDll = Join-Path $PSScriptRoot '..\src\Archive.Core\bin\Debug\netstandard2.0\Archive.Core.dll'
if (-not (Test-Path $coreDll)) { throw "未找到 Archive.Core.dll（先构建解决方案）：$coreDll" }
Add-Type -Path $coreDll
Add-Type -AssemblyName System.Data | Out-Null

function New-Conn([string]$db) { New-Object System.Data.SqlClient.SqlConnection "Server=$SqlServer;Database=$db;User Id=$SqlUser;Password=$password;TrustServerCertificate=True;Encrypt=True;Connect Timeout=15" }
function Add-Param($cmd, $name, $value) { $p = $cmd.CreateParameter(); $p.ParameterName = $name; $p.Value = $value; [void]$cmd.Parameters.Add($p) }

if ($SiteUrls.Count -eq 0) { $SiteUrls = @($SiteUrl) }
Write-Host ("待验收站点（{0}）: {1}" -f $SiteUrls.Count, ($SiteUrls -join ' , '))

# ---- 站点定位（配置库 → 内容库 → 根 Web）----
$targets = @()
foreach ($su in $SiteUrls) {
    $siteMapPath = [Archive.Core.Scan.FastScanDiscoverySql]::SiteMapPath($su)
    $rootPath = [Archive.Core.Scan.FastScanDiscoverySql]::RootPath($su)
    $conn = New-Conn $ConfigDb; $conn.Open()
    $cmd = $conn.CreateCommand(); $cmd.CommandText = [Archive.Core.Scan.FastScanDiscoverySql]::ConfigDbContentDatabase
    Add-Param $cmd '@SitePath' $siteMapPath
    $contentDb = [string]$cmd.ExecuteScalar(); $conn.Close()
    if ([string]::IsNullOrWhiteSpace($contentDb)) { throw "配置库未解析到内容库：$siteMapPath" }
    $conn = New-Conn $contentDb; $conn.Open()
    $cmd = $conn.CreateCommand(); $cmd.CommandText = [Archive.Core.Scan.FastScanDiscoverySql]::ContentDbRootWeb
    Add-Param $cmd '@Root' $rootPath
    $rd = $cmd.ExecuteReader(); $siteId = $null; $rootWebId = $null; $fullUrl = ''; $auditFlags = 0
    while ($rd.Read()) { $siteId = $rd[0]; $rootWebId = $rd[1]; $fullUrl = $rd[2]; $auditFlags = if ($rd.IsDBNull(3)) { 0 } else { [int64]$rd[3] } }
    $rd.Close()
    if ($null -eq $siteId) { throw "内容库未找到站点根 Web：$rootPath（内容库 $contentDb）" }
    Write-Host ("  定位 {0} → 内容库={1} SiteId={2} RootWebId={3} AuditFlags={4}" -f $su, $contentDb, $siteId, $rootWebId, $auditFlags)
    $targets += [pscustomobject]@{ SiteUrl = $su; Conn = $conn; SiteId = $siteId; RootWebId = $rootWebId; RootPath = $rootPath }
}

# ---- 每轮：扫描 + 判定（全部站点）----
$siteSignatures = @{}
foreach ($i in 1..$Rounds) {
    $roundParts = @()
    foreach ($t in $targets) {
    $rootNext = [Archive.Core.Scan.FastScanSql]::NextPrefix($t.RootPath)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $rows = New-Object 'System.Collections.Generic.List[Archive.Core.Scan.FastScanRow]'
    $rawCount = 0
    $cmd = $t.Conn.CreateCommand(); $cmd.CommandText = [Archive.Core.Scan.FastScanSql]::Text; $cmd.CommandTimeout = 300
    Add-Param $cmd '@SiteId' $t.SiteId; Add-Param $cmd '@WebId' $t.RootWebId
    Add-Param $cmd '@Root' $t.RootPath; Add-Param $cmd '@RootNext' $rootNext
    $rd = $cmd.ExecuteReader()
    while ($rd.Read()) {
        $rawCount++
        $row = New-Object Archive.Core.Scan.FastScanRow
        $row.DirName = if ($rd.IsDBNull(0)) { $null } else { $rd.GetString(0) }
        $row.LeafName = if ($rd.IsDBNull(1)) { $null } else { $rd.GetString(1) }
        $row.Type = [int]$rd.GetValue(2)
        $row.ModifiedUtc = if ($rd.IsDBNull(3)) { $null } else { [datetime]$rd.GetValue(3) }
        $row.Length = if ($rd.IsDBNull(4)) { 0 } else { [int64]$rd.GetValue(4) }
        $row.CreatedUtc = if ($rd.IsDBNull(6)) { $null } else { [datetime]$rd.GetValue(6) }
        $rows.Add($row)
    }
    $rd.Close()

    $spec = New-Object Archive.Core.Models.ArchivePolicySpec
    $spec.PolicyId = 1
    $spec.ScopeSiteUrl = $t.SiteUrl
    $spec.FolderServerRelativeUrl = '/' + $t.RootPath
    $spec.ListServerRelativeUrl = '/' + $t.RootPath
    $spec.LastModifiedDays = if ($LastModifiedDays -gt 0) { $LastModifiedDays } else { $null }
    $spec.MinFileSizeBytes = $MinFileSizeMb * 1MB
    $spec.ExcludeProtected = $true
    $spec.ExcludeSystemPaths = $true
    $spec.RecentModifyGuardDays = 0

    $now = (Get-Date).ToUniversalTime()
    $hits = [Archive.Core.Scan.FastScanMatcher]::Filter($t.SiteUrl, $t.RootWebId, $rows, $spec, $now)
    $files = @($rows | Where-Object { $_.Type -eq 0 }).Count
    $sw.Stop()

    $sample = @($hits | Select-Object -First 3 | ForEach-Object { $_.Item2.ServerRelativeUrl }) -join ' ; '
    Write-Host ("第 {0} 轮 · {1}：AllDocs 行={2}（文件 {3} / 文件夹 {4}）→ 最终候选 {5}；耗时 {6} ms" -f $i, $t.RootPath, $rawCount, $files, ($rawCount - $files), $hits.Count, $sw.ElapsedMilliseconds)
    Write-Host ("    样本：{0}" -f $sample)
    # 每站点各记一条签名：多站点场景下"跨站一致"毫无意义，只要求"同站点跨轮一致"（2026-09-19 修正）
    if (-not $siteSignatures.ContainsKey($t.RootPath)) { $siteSignatures[$t.RootPath] = New-Object System.Collections.ArrayList }
    [void]$siteSignatures[$t.RootPath].Add(("{0}|{1}|{2}" -f $rawCount, $files, $hits.Count))
    $roundParts += ("{0}:rows={1},files={2},cand={3}" -f $t.RootPath, $rawCount, $files, $hits.Count)
    }
    Write-Host ("第 {0} 轮汇总：{1}" -f $i, ($roundParts -join ' | '))
}
$targets | ForEach-Object { $_.Conn.Close() }

# ---- 4. 稳定性断言（按站点分别比对各轮签名）----
if ($siteSignatures.Count -eq 0) { Write-Host '没有可验收的站点，失败' -ForegroundColor Red; exit 1 }
$unstable = @()
$summaryLines = @()
foreach ($k in ($siteSignatures.Keys | Sort-Object)) {
    $sigs = @($siteSignatures[$k])
    $distinct = @($sigs | Select-Object -Unique)
    if ($distinct.Count -ne 1) { $unstable += ("{0}: {1}" -f $k, ($sigs -join ' , ')) }
    $summaryLines += ("{0} → {1}（{2} 轮）" -f $k, $distinct[0], $sigs.Count)
}
if ($unstable.Count -gt 0) {
    Write-Host "不稳定：$($unstable -join ' ; ')" -ForegroundColor Red
    exit 1
}
Write-Host ("验收通过：{0} 个站点各 {1} 轮结果一致 —— {2}" -f $siteSignatures.Count, $Rounds, ($summaryLines -join ' ; ')) -ForegroundColor Green
