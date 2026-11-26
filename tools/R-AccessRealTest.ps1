<#
.SYNOPSIS
访问热度条件「真数据」端到端测试：用真实的 IIS 访问日志（不是人工上报）驱动归档判定。

.DESCRIPTION
与 tools/E2E-AccessConditionTest.ps1 的区别：
  · 那份脚本自己伪造可信起点（trustedSince=2 年前）并用测试采集器上报访问记录——只验证中心侧判定逻辑；
  · 本脚本跑**生产链路**：文件由 SOM 建立（服务器侧写入不产生访问记录）→ 用真实 HTTP GET 打一个文件
    （IIS 记录、Access.Collector 采集、中心 doc_access_summary 落库）→ 由**现场安装的归档 Agent**
    扫描并按 lastAccessDays 条件归档。可信起点取真实采集器的值，不做任何伪造。

四个文件的期望矩阵（策略 lastAccessDays=1）：
  acc-a.docx  真实 HTTP GET（刚刚访问）        → 不归档（最近 1 天内有访问）
  acc-b.docx  从未访问（无任何访问记录）        → 归档（无访问记录 = 命中"超过 N 天未访问"）
  acc-c.docx  模拟 10 天前访问（真实链路外的噪声：仅回填中心汇总表）→ 归档
  acc-d.docx  模拟 12 小时前访问               → 不归档

校验项：
  1) 4 个文件建立成功且修改时间回填 30 天前；
  2) 真实 GET 得到 200，且中心 doc_access_summary 出现该文档（last_access ≈ 现在）——证明"真数据"入库；
  3) 归档 Agent 扫描后：acc-b / acc-c 变占位，acc-a / acc-d 仍是真实文件；
  4) 占位内容可读、归档项 SHA 与源文件一致。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryRel = '/sites/ArchTest01/Shared Documents',
    [string]$FolderName = 'acc-real',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [int]$WaitSeconds = 900,
    [int]$FastScanIntervalSeconds = 30,
    [string]$AccessCollectorExe = 'C:\SharePointMonitoring\AccessCollector\Access.Collector.exe',
    [string]$CenterAppSettings = 'C:\SharePointMonitoring\Api\appsettings.json',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\r-access-real.log',
    [string]$ResultPath = 'C:\SharePointMonitoring\tools\r-access-real.json'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# R-AccessReal " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

try { Add-Type -AssemblyName System.IO.Compression -ErrorAction Stop } catch { }
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch { }

# ---------- 中心 API ----------
function CenterGet([string]$path) {
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 180
}
function CenterPost([string]$path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Post -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } `
        -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 180
}
function CenterPut([string]$path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Put -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } `
        -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 180
}

# ---------- 中心库直连（只用于本测试的回填与断言） ----------
function CenterConn {
    $cs = (Get-Content $CenterAppSettings -Raw -Encoding UTF8 | ConvertFrom-Json).Monitoring.ConnectionString
    $c = New-Object System.Data.SqlClient.SqlConnection $cs; $c.Open(); return $c
}
function SqlScalar([string]$sql) {
    $c = CenterConn
    try { $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 120; return $cmd.ExecuteScalar() } finally { $c.Close() }
}
function SqlQuery([string]$sql) {
    $c = CenterConn
    try {
        $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 120
        $rd = $cmd.ExecuteReader(); $out = @()
        while ($rd.Read()) {
            $row = [ordered]@{}
            for ($i = 0; $i -lt $rd.FieldCount; $i++) { $row[$rd.GetName($i)] = $(if ($rd.IsDBNull($i)) { $null } else { $rd.GetValue($i) }) }
            $out += [pscustomobject]$row
        }
        $rd.Close(); return $out
    } finally { $c.Close() }
}
function SqlExec([string]$sql) {
    $c = CenterConn
    try { $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 120; return $cmd.ExecuteNonQuery() } finally { $c.Close() }
}

# ---------- 造数据 ----------
function Add-ZipEntry($zip, [string]$name, [string]$text) {
    $e = $zip.CreateEntry($name, [System.IO.Compression.CompressionLevel]::Optimal)
    $s = $e.Open()
    $b = [Text.Encoding]::UTF8.GetBytes($text)
    $s.Write($b, 0, $b.Length)
    $s.Close()
}
function New-MinimalDocxBytes([string]$text) {
    $ct = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>'
    $rels = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>'
    $doc = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>' + $text + '</w:t></w:r></w:p></w:body></w:document>'
    # 现场踩坑（2026-09-22）：用 MemoryStream 造包时，PS 5.1 上产出的 zip 里混进了
    # `[trash]/00000000...` 条目（写入 945 字节，SP 里却是 8776 字节），导致"源 SHA 对不上"的
    # 假失败。改成先落临时文件再读字节，包结构稳定可核对。
    $tmp = Join-Path $env:TEMP ([guid]::NewGuid().ToString('N') + '.docx')
    $fs = [System.IO.File]::Open($tmp, [System.IO.FileMode]::Create, [System.IO.FileAccess]::ReadWrite)
    $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create, $true)
    Add-ZipEntry $zip '[Content_Types].xml' $ct
    Add-ZipEntry $zip '_rels/.rels' $rels
    Add-ZipEntry $zip 'word/document.xml' $doc
    $zip.Dispose()
    $fs.Dispose()
    $bytes = [System.IO.File]::ReadAllBytes($tmp)
    Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
    return $bytes
}
function Read-Placeholder($spFile) {
    try { if (-not $spFile.Exists) { return $null }; $bytes = $spFile.OpenBinary() } catch { return $null }
    if (-not $bytes -or $bytes.Length -gt 4096) { return $null }
    $text = [Text.Encoding]::UTF8.GetString($bytes)
    if (-not $text.StartsWith('[SPS-ARCHIVED-V1]')) { return $null }
    $o = [ordered]@{ Length = $bytes.Length }
    foreach ($line in ($text -split "`r?`n")) {
        $i = $line.IndexOf('='); if ($i -le 0) { continue }
        $k = $line.Substring(0, $i); $v = $line.Substring($i + 1)
        if ($k -eq 'ArchiveId') { $o['ArchiveId'] = $v }
        if ($k -eq 'Sha256') { $o['Sha256'] = $v }
    }
    return [pscustomobject]$o
}
function PolicyUpsert([string]$name, [hashtable]$extra) {
    $base = @{
        name = $name; scopeSiteUrl = $SiteUrl; folderPath = $null; scopeListUrl = $null
        lastModifiedDays = $null; createdDays = $null; minFileSizeMb = 0; maxFileSizeMb = $null
        lastAccessDays = $null; accessWindowDays = 1; maxAccessCountInWindow = $null; neverAccessedOnly = $false
        includeExtensions = '.docx'; excludePaths = $null; requireApproval = $false; retentionDays = 30
        dispositionAction = 'None'; autoArchive = $true; scheduleWindow = $null
        placeholderMode = 'ReadOnlyProxy'; onlineOpenEnabled = $true; enabled = $true
    }
    foreach ($k in $extra.Keys) { $base[$k] = $extra[$k] }
    $existing = @((CenterGet '/api/archive/policies').items | Where-Object { $_.name -eq $name }) | Select-Object -First 1
    if ($existing) { CenterPut "/api/archive/policies/$($existing.id)" $base | Out-Null; return $existing.id }
    return (CenterPost '/api/archive/policies' $base).id
}

$result = [ordered]@{ startedAt = (Get-Date).ToString('s'); checks = [ordered]@{} }
$policyId = $null
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    try {
        $web = $site.OpenWeb()
        try {
            $folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
            W ("=== 1) 造数据（文档库内）：{0} ===" -f $folderRel)
            $folder = $web.GetFolder($folderRel)
            if (-not $folder.Exists) { [void]$web.Folders.Add($folderRel) }

            $names = @('acc-a.docx', 'acc-b.docx', 'acc-c.docx', 'acc-d.docx')
            $expected = [ordered]@{}
            $backfillOk = $true
            foreach ($n in $names) {
                $text = 'R-AccessReal test payload for ' + $n + ' at ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
                $bytes = New-MinimalDocxBytes $text
                [void]$web.Files.Add("$folderRel/$n", $bytes, $true)
                $f = $web.GetFile("$folderRel/$n")
                # 断言"写进去多少字节，SP 里就是多少字节"——否则后面所有 SHA 比对都是假失败
                $stored = $null
                try { $stored = $f.OpenBinary() } catch { }
                if ($null -eq $stored -or $stored.Length -ne $bytes.Length) {
                    W ("  !!! {0} 上传 {1} 字节，SP 实际 {2} 字节（不一致）" -f $n, $bytes.Length, $(if ($null -eq $stored) { 'null' } else { $stored.Length }))
                }
                if ($null -eq $f.Item) { W ("  X {0} 的 SPFile.Item 为 null（不在文档库内）" -f $n); $backfillOk = $false }
                else {
                    $f.Item['Modified'] = (Get-Date).AddDays(-30)
                    $f.Item.Update()
                    $mod = $web.GetFile("$folderRel/$n").Item['Modified']
                    W ("  {0} 上传={1} 字节 SP={2} 字节 修改时间回填={3:yyyy-MM-dd}" -f $n, $bytes.Length, $stored.Length, $mod)
                }
                # 以 SP 实际存储的字节为准算期望 SHA（SP 可能改写元数据/结构）
                $expected[$n] = [pscustomobject]@{
                    Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $stored)) -Algorithm SHA256).Hash.ToLowerInvariant()
                    Length = $stored.Length
                }
            }
            $result.checks['filesCreated'] = ($expected.Count -eq 4) -and $backfillOk

            W "=== 2) 真实 HTTP GET（写进 IIS 日志 → 采集器采集） ==="
            # 站点路径要减掉，否则 URL 会变成 /sites/ArchTest01/acc-real/...（实测 404，采集器只看到噪声）
            $sitePath = ([Uri]$SiteUrl).AbsolutePath.TrimEnd('/')
            $relUnderSite = $folderRel.Substring($sitePath.Length)      # 例：/Shared Documents/acc-real
            $getUrl = $SiteUrl.TrimEnd('/') + $relUnderSite + '/acc-a.docx'
            $handler = New-Object System.Net.Http.HttpClientHandler
            $handler.UseProxy = $false
            $handler.UseDefaultCredentials = $true
            $http = New-Object System.Net.Http.HttpClient($handler)
            $getStatus = -1
            try {
                $r = $http.GetAsync($getUrl).GetAwaiter().GetResult()
                $getStatus = [int]$r.StatusCode
                $gotBody = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
                W ("  GET {0} -> {1}，返回 {2} 字节" -f $getUrl, $getStatus, $gotBody.Length)
            } catch { W ("  GET 失败：" + $_.Exception.Message) }
            finally { $http.Dispose(); $handler.Dispose() }
            $result.checks['realHttpGetOk'] = ($getStatus -eq 200)

            # IIS 是**缓冲写日志**的（实测同一秒的请求要 30–60 秒后才落到 u_ex*.log），
            # 直接跑采集会得到"接受=0"。先等一拍再采集。
            W "  等待 IIS 日志落盘（60s）..."
            Start-Sleep -Seconds 60
            W "=== 3) 跑一轮访问采集（现场 exe，--console --once） ==="
            $collectorOut = & $AccessCollectorExe --console --once 2>&1
            $collectorOut | Select-Object -Last 6 | ForEach-Object { W ('  ' + $_) }

            $normA = ($folderRel + '/acc-a.docx').ToLowerInvariant()
            $normC = ($folderRel + '/acc-c.docx').ToLowerInvariant()
            $normD = ($folderRel + '/acc-d.docx').ToLowerInvariant()

            $realRow = $null
            for ($i = 0; $i -lt 30; $i++) {
                $realRow = SqlQuery ("SELECT TOP 1 doc_url_norm, last_access_utc, access_count_30d, sources, updated_at FROM doc_access_summary WHERE doc_url_norm = N'" + $normA.Replace("'", "''") + "'")
                if (@($realRow).Count -gt 0) { break }
                Start-Sleep -Seconds 10
                # 每 60 秒补跑一轮采集器：IIS 日志可能在我们第一次采集之后才落盘
                if (($i % 6) -eq 5) {
                    W '  补跑一轮访问采集...'
                    & $AccessCollectorExe --console --once 2>&1 | Select-Object -Last 3 | ForEach-Object { W ('    ' + $_) }
                }
            }
            if (@($realRow).Count -gt 0) {
                W ("  acc-a 真实访问记录：last_access={0:yyyy-MM-dd HH:mm:ss} count30d={1} sources={2}" -f $realRow[0].last_access_utc, $realRow[0].access_count_30d, $realRow[0].sources)
            } else { W "  !!! acc-a 未在 doc_access_summary 中出现（真实采集链路未生效）" }
            $result.checks['realAccessCaptured'] = (@($realRow).Count -gt 0)

            W "=== 4) 回填两个「模拟访问时刻」（仅改中心汇总表，用于覆盖「有记录但很旧/很新」分支） ==="
            $now = (Get-Date).ToUniversalTime()
            $siteUrlSql = $SiteUrl.Replace("'", "''")
            $insC = "DELETE FROM doc_access_summary WHERE doc_url_norm = N'" + $normC.Replace("'", "''") + "'; INSERT INTO doc_access_summary (site_url, doc_url_norm, last_access_utc, last_view_utc, last_write_utc, access_count_30d, access_count_180d, access_count_365d, sources, updated_at) VALUES (N'" + $siteUrlSql + "', N'" + $normC.Replace("'", "''") + "', '" + $now.AddDays(-10).ToString('yyyy-MM-ddTHH:mm:ss.fff') + "', '" + $now.AddDays(-10).ToString('yyyy-MM-ddTHH:mm:ss.fff') + "', NULL, 1, 1, 1, N'TEST-SEED', '" + $now.ToString('yyyy-MM-ddTHH:mm:ss.fff') + "');"
            $insD = "DELETE FROM doc_access_summary WHERE doc_url_norm = N'" + $normD.Replace("'", "''") + "'; INSERT INTO doc_access_summary (site_url, doc_url_norm, last_access_utc, last_view_utc, last_write_utc, access_count_30d, access_count_180d, access_count_365d, sources, updated_at) VALUES (N'" + $siteUrlSql + "', N'" + $normD.Replace("'", "''") + "', '" + $now.AddHours(-12).ToString('yyyy-MM-ddTHH:mm:ss.fff') + "', '" + $now.AddHours(-12).ToString('yyyy-MM-ddTHH:mm:ss.fff') + "', NULL, 1, 1, 1, N'TEST-SEED', '" + $now.ToString('yyyy-MM-ddTHH:mm:ss.fff') + "');"
            [void](SqlExec $insC); [void](SqlExec $insD)
            W ("  acc-c 回填 = 10 天前；acc-d 回填 = 12 小时前")

            W "=== 5) 建/更新策略：lastAccessDays=1，整目录 acc-real，自动归档 ==="
            $policyId = PolicyUpsert 'R-AccessReal-1天未访问' @{
                folderPath = $folderRel; lastAccessDays = 1; accessWindowDays = 1
                neverAccessedOnly = $false; minFileSizeMb = 0; includeExtensions = '.docx'
                retentionDays = 30; autoArchive = $true; enabled = $true
            }
            $pol = (CenterGet '/api/archive/policies').items | Where-Object { $_.id -eq $policyId }
            W ("  策略 id={0} lastAccessDays={1} folder={2} enabled={3}" -f $policyId, $pol.lastAccessDays, $pol.folderPath, $pol.enabled)
            $result.checks['policyCreated'] = ($pol.lastAccessDays -eq 1)

            W "=== 6) 等待现场 Agent 扫描/归档（间隔 {0}s，最多 {1}s） ===" -f $FastScanIntervalSeconds, $WaitSeconds
            $deadline = (Get-Date).AddSeconds($WaitSeconds)
            $ph = [ordered]@{}
            while ((Get-Date) -lt $deadline) {
                Start-Sleep -Seconds 15
                $ph = [ordered]@{}
                foreach ($n in $names) { $x = Read-Placeholder $web.GetFile("$folderRel/$n"); if ($x) { $ph[$n] = $x } }
                $reason = ''
                $rows = SqlQuery ("SELECT leaf_name, hit_reason FROM archive_scan_item WHERE policy_id = " + $policyId + " AND review_status <> 'Rejected'")
                if (@($rows).Count -gt 0) { $reason = (@($rows | ForEach-Object { $_.leaf_name + '=' + $_.hit_reason }) -join ' | ') }
                W ("  占位 {0}/{1} [{2}]；扫描候选: {3}" -f $ph.Count, $names.Count, (($ph.Keys) -join ','), $reason)
                if ($ph.Contains('acc-b.docx') -and $ph.Contains('acc-c.docx')) { break }
            }
            $bArchived = $ph.Contains('acc-b.docx'); $cArchived = $ph.Contains('acc-c.docx')
            $aArchived = $ph.Contains('acc-a.docx'); $dArchived = $ph.Contains('acc-d.docx')
            W ("  结果：真实访问过(a)被归档={0}（期望 False）| 从未访问(b)={1}（期望 True）| 10天前访问(c)={2}（期望 True）| 12小时前访问(d)={3}（期望 False）" -f $aArchived, $bArchived, $cArchived, $dArchived)
            $result.checks['neverAccessedArchived'] = $bArchived
            $result.checks['staleAccessArchived'] = $cArchived
            $result.checks['recentRealAccessSkipped'] = (-not $aArchived)
            $result.checks['recentSeedAccessSkipped'] = (-not $dArchived)

            W "=== 7) 归档内容完整性（archive_item.sha256 与源文件比对） ==="
            $shaOk = $true
            foreach ($n in @('acc-b.docx', 'acc-c.docx')) {
                if (-not $ph.Contains($n)) { $shaOk = $false; W ("  X {0} 未归档，无法校验" -f $n); continue }
                $aid = $ph[$n].ArchiveId
                $row = SqlQuery ("SELECT TOP 1 sha256, file_length, is_deduplicated FROM archive_item WHERE archive_id = N'" + $aid.Replace("'", "''") + "'")
                $ok = (@($row).Count -gt 0) -and ($row[0].sha256 -eq $expected[$n].Sha256)
                if (-not $ok) { $shaOk = $false }
                W ("  {0} {1}：archive_id={2} item.sha={3}" -f $(if ($ok) { 'OK' } else { 'X' }), $n, $aid, $(if ($ok) { '一致' } else { '不符' }))
            }
            $result.checks['archivedShaMatches'] = $shaOk
        } finally { $web.Dispose() }
    } finally { $site.Dispose() }
} catch {
    W ("异常：" + $_.Exception.Message)
    W ("  行 {0}：{1}" -f $_.InvocationInfo.ScriptLineNumber, ($_.InvocationInfo.Line -replace '\s+', ' '))
    $result.checks['exception'] = $_.Exception.Message
}
$failed = @($result.checks.Keys | Where-Object { -not ($result.checks[$_] -is [bool]) -or -not $result.checks[$_] })
$result['failed'] = $failed
$result['passed'] = ($failed.Count -eq 0)
$result['finishedAt'] = (Get-Date).ToString('s')
$result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ResultPath -Encoding UTF8
W ("检查项：" + (($result.checks.Keys | ForEach-Object { "$_=$($result.checks[$_])" }) -join ' '))
W ("结果：" + $(if ($failed.Count -eq 0) { '访问热度（真数据）测试 全部通过' } else { '失败项 ' + ($failed -join ', ') }))
W 'r-access-real-done'
