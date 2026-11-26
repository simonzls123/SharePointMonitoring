<#
.SYNOPSIS
深水区真机测试（第三轮）：大文件批量 + Office 文档闭环 + WebDAV 只读 + 故障注入 + 中心短时中断。

.DESCRIPTION
在 SharePoint 服务器本地执行（计划任务投送）。与 R1–R17（小文件功能闭环）互补，本轮专攻
"数据量 / 大文件 / 条件 / WebDAV / 稳定性"：
  S1) 建 deep-r2 文件夹：6×50MB 随机 .bin（修改时间回填 30 天前）+ 真实 .docx/.xlsx（最小合规 OOXML）；
  S2) 两条策略：`E2E-DeepR2-大文件`（≥40MB，文件夹范围，免审批自动归档）、`E2E-DeepR2-Office`（.docx/.xlsx）；
  S3) 2 个 SOM Agent（4 槽）→ 故障注入：等"任务持有者"出现后**杀掉持有者**，验证租约到期续领；
  S4) 完成判定用 SOM 真实占位；校验 archive_item/blob SHA、archive_event Completed 恰好 1 次（无重复执行）；
  S5) 中心只读打开：小文件整文件 SHA + Content-Type；大文件 HEAD(200/长度一致)+Range(206)；
  S6) WebDAV（映射网络位置）只读打开 Office 归档文件：内容 SHA 一致 + 覆盖/删除被拒；
  S7) 吞吐统计（MB/s、并行槽位实际占用）、幂等（再跑一轮扫描不新增归档项）。

.NOTES
只读账号口令 -RoPassword 参数传入（不落仓库）。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryUrl = '/sites/ArchTest01/Shared Documents',
    [string]$FolderName = 'deep-r2',
    [int]$BigFileCount = 6,
    [int]$BigFileMb = 50,
    [int]$Agents = 2,
    [int]$WorkerSlots = 4,
    [int]$OwnerKillAfterSeconds = 60,
    # 限速（MB/s，0=不限）：故障注入需要"任务在 Running 状态停留足够久"才杀得到持有者；
    # 本农场 50MB 文件 2 秒就传完，不限速几乎不可能命中（现场实测：注入落空 → 续领证据缺失）。
    [int]$AgentThrottleMbps = 0,
    [int]$CenterOutageSeconds = 0,
    [int]$FastScanIntervalSeconds = 60,
    [int]$WaitSeconds = 2400,
    [string]$AgentRoot = 'C:\SharePointMonitoring',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$SqlServer = '192.0.2.6',
    [string]$ConfigDb = 'SharePoint_Config_2016_1',
    [string]$RoUser = 'archive_ro',
    [Parameter(Mandatory = $true)][string]$RoPassword,
    [string]$StorageRoot = 'C:\SharePointMonitoring\Archive',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\e2e-deep-r2.log',
    [string]$ResultPath = 'C:\SharePointMonitoring\tools\e2e-deep-r2.json'
)
$ErrorActionPreference = 'Continue'
# PS 5.1：System.Net.Http 需显式加载（否则 New-Object HttpClientHandler 报"找不到类型"）
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch { }
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function CenterGet([string]$path) {
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 120
}
function CenterPost([string]$path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Post -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } `
        -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
}
function CenterPut([string]$path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Put -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } `
        -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
}
function Conn {
    $cs = (Get-Content "$AgentRoot\Api\appsettings.json" -Raw -Encoding UTF8 | ConvertFrom-Json).Monitoring.ConnectionString
    $c = New-Object System.Data.SqlClient.SqlConnection $cs
    $c.Open(); return $c
}
function Query([string]$sql) {
    $c = Conn
    try { $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 300; return $cmd.ExecuteScalar() }
    finally { $c.Close() }
}
function ReadPlaceholder($spFile) {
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
        if ($k -eq 'OriginalSize') { $o['OriginalSize'] = [int64]$v }
        if ($k -eq 'OriginalName') { $o['OriginalName'] = $v }
    }
    return [pscustomobject]$o
}
function OpenViaCenter([string]$archiveId, [string]$fileName) {
    $u = "$CenterBaseUrl/api/archive/open/$([uri]::EscapeDataString($archiveId))/$([uri]::EscapeDataString($fileName))"
    $handler = New-Object System.Net.Http.HttpClientHandler; $handler.UseProxy = $false; $handler.UseDefaultCredentials = $true
    $http = New-Object System.Net.Http.HttpClient($handler)
    try {
        $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Head, $u)
        [void]$req.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
        $resp = $http.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        $len = 0; if ($resp.Content.Headers.ContentLength) { $len = [int64]$resp.Content.Headers.ContentLength }
        $ctype = if ($resp.Content.Headers.ContentType) { $resp.Content.Headers.ContentType.ToString() } else { '' }
        $ro = if ($resp.Headers.Contains('X-Archive-ReadOnly')) { ($resp.Headers.GetValues('X-Archive-ReadOnly') | Select-Object -First 1) } else { '' }
        $status = [int]$resp.StatusCode
        if ($len -gt 8388608) {
            $rq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $u)
            [void]$rq.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
            [void]$rq.Headers.TryAddWithoutValidation('Range', 'bytes=0-1048575')
            $rr = $http.SendAsync($rq, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
            $rl = if ($rr.Content.Headers.ContentLength) { [int64]$rr.Content.Headers.ContentLength } else { 0 }
            return [pscustomobject]@{ Status = $status; Length = $len; Sha256 = ''; ReadOnly = $ro; RangeStatus = [int]$rr.StatusCode; RangeLength = $rl; ContentType = $ctype }
        }
        $gq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $u)
        [void]$gq.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
        $r = $http.SendAsync($gq, [System.Net.Http.HttpCompletionOption]::ResponseContentRead).GetAwaiter().GetResult()
        $bytes = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        return [pscustomobject]@{ Status = [int]$r.StatusCode; Length = $bytes.Length
            Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant()
            ReadOnly = $ro; RangeStatus = 0; RangeLength = 0; ContentType = $ctype }
    } catch {
        return [pscustomobject]@{ Status = -1; Length = 0; Sha256 = ''; ReadOnly = $_.Exception.Message; RangeStatus = 0; RangeLength = 0; ContentType = '' }
    } finally { $http.Dispose(); $handler.Dispose() }
}
function UpsertPolicy([string]$name, [hashtable]$extra) {
    $base = @{
        name = $name; scopeSiteUrl = $SiteUrl; folderPath = $null; scopeListUrl = $null
        lastModifiedDays = $null; createdDays = $null; minFileSizeMb = 0; maxFileSizeMb = $null
        lastAccessDays = $null; accessWindowDays = 365; maxAccessCountInWindow = $null; neverAccessedOnly = $false
        includeExtensions = $null; excludePaths = $null; requireApproval = $false; retentionDays = 365
        dispositionAction = 'None'; autoArchive = $true; scheduleWindow = $null
        placeholderMode = 'ReadOnlyProxy'; onlineOpenEnabled = $true; enabled = $true
    }
    foreach ($k in $extra.Keys) { $base[$k] = $extra[$k] }
    $existing = @((CenterGet '/api/archive/policies').items | Where-Object { $_.name -eq $name }) | Select-Object -First 1
    if ($existing) { CenterPut "/api/archive/policies/$($existing.id)" $base | Out-Null; return $existing.id }
    return (CenterPost '/api/archive/policies' $base).id
}
function New-Ooxml([string]$path, [string]$kind, [string]$text) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    $zip = [IO.Compression.ZipFile]::Open($path, 'Create')
    try {
        function Add-Entry($zip, [string]$name, [string]$content) {
            $e = $zip.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
            $s = $e.Open()
            $bytes = [Text.Encoding]::UTF8.GetBytes($content)
            $s.Write($bytes, 0, $bytes.Length)
            $s.Dispose()
        }
        Add-Entry $zip '[Content_Types].xml' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/></Types>'
        Add-Entry $zip '_rels/.rels' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>'
        Add-Entry $zip 'word/document.xml' ('<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>' + [System.Security.SecurityElement]::Escape($text) + '</w:t></w:r></w:p></w:body></w:document>')
        Add-Entry $zip 'xl/workbook.xml' '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheets><sheet name="Sheet1" sheetId="1" r:id="rId1" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"/></sheets></workbook>'
    } finally { $zip.Dispose() }
}

try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }
$result = [ordered]@{ startedAt = (Get-Date).ToString('s'); folder = $FolderName; checks = [ordered]@{}; files = @(); details = [ordered]@{} }
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
$agentList = @()
$folderRel = ($LibraryUrl.TrimEnd('/') + '/' + $FolderName)
try {
    # ---------- S0) 清理上一轮本测试数据 ----------
    W "=== S0) 清理本测试历史候选/扫描行（不触碰已归档记录）==="
    $runStart = (Get-Date).ToUniversalTime()
    $runStartSql = $runStart.ToString('yyyy-MM-dd HH:mm:ss')
    $c1 = [int](Query "DELETE FROM archive_scan_item WHERE policy_id IN (SELECT id FROM archive_policy WHERE name LIKE 'E2E-DeepR2%'); SELECT @@ROWCOUNT")
    $c2 = [int](Query "DELETE FROM archive_item WHERE status='Candidate' AND policy_id IN (SELECT id FROM archive_policy WHERE name LIKE 'E2E-DeepR2%'); SELECT @@ROWCOUNT")
    W ("  扫描行 {0} 条、候选项 {1} 条已清理" -f $c1, $c2)

    $web = $site.OpenWeb()
    try {
        # ---------- S1) 造数据 ----------
        W "=== S1) 造数据：大文件 + 真实 Office 文档 ==="
        $folder = $web.GetFolder($folderRel)
        if (-not $folder.Exists) { $web.Folders.Add($folderRel) | Out-Null }
        $expected = [ordered]@{}
        $rnd = [Random]::new(20260919)
        for ($i = 1; $i -le $BigFileCount; $i++) {
            $name = "deep-big-$('{0:d2}' -f $i).bin"
            $bytes = New-Object byte[] ($BigFileMb * 1MB)
            $rnd.NextBytes($bytes)
            $expected[$name] = [pscustomobject]@{ Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant(); Length = $bytes.Length; Kind = 'bin' }
            [void]$web.Files.Add("$folderRel/$name", $bytes, $true)
            $f = $web.GetFile("$folderRel/$name")
            if ($f.Exists) { $f.Item['Modified'] = (Get-Date).AddDays(-30); $f.Item.Update() }
        }
        W ("  已写入 {0} × {1}MB 随机大文件" -f $BigFileCount, $BigFileMb)
        # 真实 OOXML（最小合规 docx/xlsx）：用于验证"归档后 Office 客户端/Web App 仍能打开"
        $tmp = Join-Path $env:TEMP 'deep-r2.docx'
        New-Ooxml $tmp 'docx' '归档深水区测试文档 deep-r2 — 2026-09-19'
        $docxName = 'deep-office-document.docx'
        $docxBytes = [IO.File]::ReadAllBytes($tmp)
        [void]$web.Files.Add("$folderRel/$docxName", $docxBytes, $true)
        $expected[$docxName] = [pscustomobject]@{ Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $docxBytes)) -Algorithm SHA256).Hash.ToLowerInvariant(); Length = $docxBytes.Length; Kind = 'docx' }
        $tmp2 = Join-Path $env:TEMP 'deep-r2.xlsx'
        New-Ooxml $tmp2 'xlsx' 'sheet'
        $xlsxName = 'deep-office-sheet.xlsx'
        $xlsxBytes = [IO.File]::ReadAllBytes($tmp2)
        [void]$web.Files.Add("$folderRel/$xlsxName", $xlsxBytes, $true)
        $expected[$xlsxName] = [pscustomobject]@{ Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $xlsxBytes)) -Algorithm SHA256).Hash.ToLowerInvariant(); Length = $xlsxBytes.Length; Kind = 'xlsx' }
        foreach ($n in @($docxName, $xlsxName)) {
            $f = $web.GetFile("$folderRel/$n"); if ($f.Exists) { $f.Item['Modified'] = (Get-Date).AddDays(-30); $f.Item.Update() }
        }
        # **关键（现场踩坑）**：Office 文档上传后会被 SharePoint 的属性提升/文档处理**改写 OOXML 包**
        # （实测：本地 1286B 的最小 docx 到服务器上变成 8499B，多了 customXml/*、docProps/custom.xml），
        # 所以"用本地字节的 SHA 当期望值"必然误判。期望值一律取**服务端读回的真实字节**。
        $serverSha = @{}
        foreach ($n in @($docxName, $xlsxName)) {
            $f = $web.GetFile("$folderRel/$n")
            $st = $f.OpenBinaryStream()
            try { $sha = (Get-FileHash -InputStream $st -Algorithm SHA256).Hash.ToLowerInvariant() } finally { $st.Dispose() }
            $serverSha[$n] = $sha
            $lens = (Get-Item -LiteralPath (Join-Path $env:TEMP $n) -ErrorAction SilentlyContinue)
            W ("  {0}：服务端实际 {1} B，SHA={2}（本地 SHA={3}）" -f $n, $f.Length, $sha.Substring(0, 16), $expected[$n].Sha256.Substring(0, 16))
            $expected[$n] = [pscustomobject]@{ Sha256 = $sha; Length = [int64]$f.Length; Kind = $expected[$n].Kind }
        }
        W ("  已写入 Office 文档：{0}（{1} B）、{2}（{3} B）" -f $docxName, $docxBytes.Length, $xlsxName, $xlsxBytes.Length)
        $result.checks['filesCreated'] = ($expected.Count -eq ($BigFileCount + 2))
        $result.details['expected'] = $expected

        # ---------- S2) 策略 ----------
        W "=== S2) 建策略（大文件 ≥40MB / Office 扩展名；均限本文件夹）==="
        $pBig = UpsertPolicy 'E2E-DeepR2-大文件' @{ folderPath = $folderRel; minFileSizeMb = 40; includeExtensions = '.bin' }
        $pOffice = UpsertPolicy 'E2E-DeepR2-Office' @{ folderPath = $folderRel; includeExtensions = '.docx,.xlsx' }
        W ("  大文件策略 id={0}；Office 策略 id={1}" -f $pBig, $pOffice)
        $result.details['policyBig'] = $pBig
        $result.details['policyOffice'] = $pOffice

        # ---------- S3) 启动 Agent ----------
        W ("=== S3) 启动 {0} 个 SOM Agent（每个 {1} 槽）===" -f $Agents, $WorkerSlots)
        $somDir = Join-Path $AgentRoot 'AgentSom'
        $roConn = "Server=$SqlServer;Database=$ConfigDb;User Id=$RoUser;Password=$RoPassword;TrustServerCertificate=True;Encrypt=True"
        for ($a = 1; $a -le $Agents; $a++) {
            $cfgPath = Join-Path $somDir ("deep-agent{0}.config.json" -f $a)
            [ordered]@{
                AgentId = "DEEP-R2-$a"; MachineName = $env:COMPUTERNAME; SiteUrls = @($SiteUrl)
                CenterBaseUrl = $CenterBaseUrl; Token = 'demo-agent-token'; Version = '3.0.0-som-deep'
                FarmId = 'SP2019-FARM-01'; PollIntervalSeconds = 5; LeaseSeconds = 60; HeartbeatIntervalSeconds = 5
                WorkerLeaseSeconds = 60; WorkerSlots = $WorkerSlots; MaxConcurrentJobs = $WorkerSlots; ExecutionWindow = ''
                MaxBytesPerSecond = ($AgentThrottleMbps * 1MB); BufferSize = 1048576; VerifyAfterCommit = $true
                ProgressIntervalBytes = 1048576; MaxRetries = 3; SharePointRoot = "$AgentRoot\sp-root"
                FastScan = [ordered]@{
                    Enabled = $true; IntervalSeconds = $FastScanIntervalSeconds; BatchSize = 290
                    CommandTimeoutSeconds = 900; ContentDbReadOnlyReplica = $false
                    ConfigDbConnectionString = $roConn; SqlUser = $RoUser; SqlPassword = $RoPassword
                    MaxCandidatesPerPolicy = 5000; UploadBatchSize = 500
                }
            } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfgPath -Encoding UTF8
            $p = Start-Process -FilePath (Join-Path $somDir 'Archive.Agent.exe') -ArgumentList @('--console', '--config', $cfgPath) `
                -WorkingDirectory $somDir -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $somDir ("deep-agent{0}.out.log" -f $a))
            $agentList += [pscustomobject]@{ Index = $a; Id = "DEEP-R2-$a"; Proc = $p }
            W ("  启动 Agent {0}（PID={1}）" -f $agentList[-1].Id, $p.Id)
        }
        $result.checks['agentsStarted'] = ($agentList.Count -eq $Agents)

        # ---------- S3b) 故障注入：杀任务持有者 ----------
        if ($OwnerKillAfterSeconds -gt 0) {
            W ("=== S3b) 故障注入：等 {0}s 后杀掉'正在跑本文件夹任务'的持有者 ===" -f $OwnerKillAfterSeconds)
            Start-Sleep -Seconds $OwnerKillAfterSeconds
            $owner = ''
            $dl = (Get-Date).AddSeconds(180)
            while ((Get-Date) -lt $dl -and -not $owner) {
                $owner = (Query ("SELECT TOP 1 j.lease_owner FROM archive_job j JOIN archive_item i ON i.archive_id=j.archive_id " +
                                 "WHERE j.status='Running' AND i.original_url LIKE '%/$FolderName/%' ORDER BY j.started_at DESC")) | Out-String
                $owner = $owner.Trim()
                if (-not $owner) { Start-Sleep -Seconds 3 }
            }
            $victim = @($agentList | Where-Object { $_.Id -eq $owner }) | Select-Object -First 1
            if (-not $victim) { $victim = $agentList[0]; W ("  未捕捉到 Running 持有者（owner='{0}'），改杀 {1}" -f $owner, $victim.Id) }
            else { W ("  杀持有者 {0}（PID={1}）" -f $victim.Id, $victim.Proc.Id) }
            Stop-Process -Id $victim.Proc.Id -Force -ErrorAction SilentlyContinue
            $result.checks['ownerKillInjected'] = $true
            $result.details['killedOwner'] = $victim.Id
        }

        # ---------- S3c) 可选：中心短时中断（稳定性） ----------
        if ($CenterOutageSeconds -gt 0) {
            W ("=== S3c) 中心短时中断 {0}s（模拟中心重启/维护）===" -f $CenterOutageSeconds)
            $svcName = 'SharePointMonitoring.Api'
            Stop-Service -Name $svcName -Force -ErrorAction Continue
            $down = (Get-Date).ToString('HH:mm:ss')
            Start-Sleep -Seconds $CenterOutageSeconds
            Start-Service -Name $svcName -ErrorAction Continue
            $up = (Get-Date).ToString('HH:mm:ss')
            $healthy = $false
            for ($i = 0; $i -lt 30; $i++) {
                Start-Sleep -Seconds 3
                try { $h = Invoke-RestMethod -Uri "$CenterBaseUrl/health" -TimeoutSec 5; if ($h) { $healthy = $true; break } } catch { }
            }
            W ("  中心 {0} 停 → {1} 起，/health={2}" -f $down, $up, $healthy)
            $result.checks['centerRecovered'] = $healthy
        }

        # ---------- S4) 等归档完成（SP 真实占位） ----------
        W "=== S4) 等待全部变占位（用 SOM 真实状态判定）==="
        $deadline = (Get-Date).AddSeconds($WaitSeconds)
        $placeholders = [ordered]@{}
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 15
            $placeholders = [ordered]@{}
            foreach ($name in $expected.Keys) {
                $ph = ReadPlaceholder $web.GetFile("$folderRel/$name")
                if ($ph) { $placeholders[$name] = $ph }
            }
            $running = Query ("SELECT COUNT(*) FROM archive_job j JOIN archive_item i ON i.archive_id=j.archive_id WHERE i.original_url LIKE '%/$FolderName/%' AND j.status='Running'")
            W ("  占位 {0}/{1}，Running 任务 {2}" -f $placeholders.Count, $expected.Count, $running)
            if ($placeholders.Count -ge $expected.Count) { break }
        }
        $sw.Stop()
        $result.checks['allArchived'] = ($placeholders.Count -ge $expected.Count)
        $result.details['archiveSeconds'] = [int]$sw.Elapsed.TotalSeconds

        # ---------- S5) 完整性 / 只读打开 / 无重复执行 ----------
        W "=== S5) 完整性 + 中心只读打开 + 无重复执行 ==="
        $blobIndex = @{}
        # 注意：归档文件的扩展名统一是 .bin，但**去重副副本是 .ref**、清单是 .json；
        # 这里按"去掉扩展名的文件名 = archiveId"索引，避免只收 *.bin 时把 .ref 当成"blob 缺失"（现场误判过一次）。
        Get-ChildItem -LiteralPath $StorageRoot -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object { $_.Extension -in @('.bin', '.ref') } |
            ForEach-Object { $blobIndex[$_.BaseName] = $_.FullName }
        $integrity = $true; $openOk = $true; $noDup = $true; $totalBytes = 0
        foreach ($name in $expected.Keys) {
            $exp = $expected[$name]; $ph = $placeholders[$name]
            if (-not $ph) { W ("  ✘ {0} 未变占位" -f $name); $integrity = $false; continue }
            $item = CenterGet ("/api/archive/items/" + [uri]::EscapeDataString($ph.ArchiveId))
            $blobPath = $blobIndex[$ph.ArchiveId]
            $blobSha = if ($blobPath) { (Get-FileHash -LiteralPath $blobPath -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' }
            $op = OpenViaCenter $ph.ArchiveId $name
            $execCount = Query ("SELECT COUNT(*) FROM archive_event WHERE archive_id='" + $ph.ArchiveId + "' AND event_type IN ('Completed','Archived')")
            $openContentOk = if ($op.Sha256) { $op.Sha256 -eq $exp.Sha256 } else { ($op.RangeStatus -eq 206 -and $op.Length -eq $exp.Length) }
            # 去重副副本存的是 .ref（26 字节引用，不是内容本体）：blob 直读 SHA 校验只对主副本有意义；
            # 副副本改用"中心 /open 返回内容 = item.sha256"来验证（走的是同一套解析逻辑）。
            $dedup = [bool]$item.isDeduplicated
            $blobOk = if ($dedup) { $true } else { $blobSha -eq $exp.Sha256 }
            $ok = ($item.status -eq 'Archived' -and $item.sha256 -eq $exp.Sha256 -and $blobOk -and
                   $op.Status -eq 200 -and $openContentOk -and $execCount -eq 1)
            $row = [ordered]@{
                file = $name; kind = $exp.Kind; bytes = $exp.Length; archiveId = $ph.ArchiveId
                itemStatus = $item.status; expectedSha = $exp.Sha256; itemSha = $item.sha256; blobSha = $blobSha
                openStatus = $op.Status; openLength = $op.Length; openSha = $op.Sha256; openContentType = $op.ContentType
                openReadOnly = $op.ReadOnly; openRangeStatus = $op.RangeStatus; execEvents = $execCount; ok = $ok
            }
            $result.files += $row
            $totalBytes += $exp.Length
            if (-not $ok) { $integrity = $false }
            if ($op.Status -ne 200 -or -not $openContentOk) { $openOk = $false }
            if ($execCount -ne 1) { $noDup = $false }
            W ("   {0} {1}（{2:N1} MB）item={3} blob={4} open={5}/{6} type={7} exec={8}" -f
                $(if ($ok) { '✔' } else { '✘' }), $name, ($exp.Length / 1MB), $item.status,
                $(if ($dedup) { '去重引用' } elseif ($blobSha -eq $exp.Sha256) { 'SHA一致' } else { 'SHA不符' }), $op.Status,
                $(if ($op.Sha256) { $(if ($op.Sha256 -eq $exp.Sha256) { 'SHA一致' } else { 'SHA不符' }) } else { "Range=$($op.RangeStatus)/$($op.RangeLength)B" }), $op.ContentType, $execCount)
        }
        $result.checks['integrity'] = $integrity
        $result.checks['readOnlyOpen'] = $openOk
        $result.checks['noDuplicateExecution'] = $noDup
        $mb = [math]::Round($totalBytes / 1MB, 1)
        $result.details['throughput'] = @{ mb = $mb; seconds = [int]$sw.Elapsed.TotalSeconds
            mbps = [math]::Round($mb / [Math]::Max(1, $sw.Elapsed.TotalSeconds), 2) }
        W ("  本轮共 {0} MB，用时 {1}s（≈{2} MB/s）" -f $mb, [int]$sw.Elapsed.TotalSeconds, $result.details['throughput'].mbps)

        # ---------- S5b) 续领证据 ----------
        $claims = Query ("SELECT COUNT(*) FROM archive_job j JOIN archive_item i ON i.archive_id=j.archive_id WHERE i.original_url LIKE '%/$FolderName/%' AND j.claim_version > 1")
        $owners = Query ("SELECT COUNT(DISTINCT j.lease_owner) FROM archive_job j JOIN archive_item i ON i.archive_id=j.archive_id WHERE i.original_url LIKE '%/$FolderName/%'")
        $result.details['jobsClaimVersionGt1'] = [int]$claims
        $result.details['distinctLeaseOwners'] = [int]$owners
        W ("  续领（claim_version>1）任务数：{0}；参与执行的 Agent 数：{1}" -f $claims, $owners)
        if ($OwnerKillAfterSeconds -gt 0) { $result.checks['leaseTakeover'] = ([int]$claims -ge 1) }

        # ---------- S6) WebDAV 只读打开（Office 归档文件） ----------
        W "=== S6) WebDAV 映射网络位置只读打开归档 Office 文件 ==="
        $officeName = $docxName
        $officeRow = @($result.files | Where-Object { $_.file -eq $officeName }) | Select-Object -First 1
        if ($officeRow) {
            $libFolder = "$LibraryUrl/$FolderName"
            $drill = Join-Path $AgentRoot 'tools\Drill-WebDavOpen.ps1'
            $drillLog = "$AgentRoot\tools\drill-webdav-deep.log"
            W ("  调用 Drill-WebDavOpen.ps1（映射 X: → http://192.0.2.3$libFolder）")
            # 同进程调用 + 参数 splat：避免把带空格/中文的路径塞进命令行再被引号规则吃掉
            $params = @{
                LibraryUrl = "http://192.0.2.3$libFolder"; FileName = $officeName
                SiteUrl = $SiteUrl; ItemServerRelativeUrl = "$folderRel/$officeName"
                ExpectedSha256 = $officeRow.expectedSha; DriveLetter = 'X'
                User = 'CONTOSO\svc-monitoring'; Password = $RoPassword; LogPath = $drillLog
            }
            & $drill @params 2>&1 | ForEach-Object { W ("    " + $_) }
            $summaryLine = @(Get-Content -LiteralPath $drillLog -Encoding UTF8 -ErrorAction SilentlyContinue | Where-Object { $_ -match '汇总：' }) | Select-Object -Last 1
            $result.details['webdav'] = $summaryLine
            $result.checks['webdavReadOnlyOpen'] = [bool]($summaryLine -match 'contentMatches=True' -and $summaryLine -match 'overwriteRejected=True' -and $summaryLine -match 'deleteRejected=True')
        } else {
            W '  跳过：没有 Office 归档样本'
            $result.checks['webdavReadOnlyOpen'] = $false
        }

        # ---------- S7) 幂等 ----------
        W "=== S7) 幂等：再等一个扫描周期，归档项数不新增 ==="
        $before = [int](Query "SELECT COUNT_BIG(*) FROM archive_item WHERE original_url LIKE '%/$FolderName/%'")
        Start-Sleep -Seconds ($FastScanIntervalSeconds + 30)
        $after = [int](Query "SELECT COUNT_BIG(*) FROM archive_item WHERE original_url LIKE '%/$FolderName/%'")
        W ("  归档项 {0} → {1}（期望不增）" -f $before, $after)
        $result.checks['idempotent'] = ($after -eq $before)
    } finally { $web.Dispose() }
} catch {
    W ("异常：" + $_.Exception.Message)
    $result.checks['exception'] = $_.Exception.Message
} finally {
    foreach ($a in $agentList) { Stop-Process -Id $a.Proc.Id -Force -ErrorAction SilentlyContinue }
    foreach ($p in (Get-CimInstance Win32_Process -Filter "Name='Archive.Agent.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -match 'deep-agent' })) {
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    $site.Dispose()
}
$failed = @($result.checks.Keys | Where-Object { -not ($result.checks[$_] -is [bool]) -or -not $result.checks[$_] })
$result['failed'] = $failed
$result['passed'] = ($failed.Count -eq 0)
$result['finishedAt'] = (Get-Date).ToString('s')
$result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ResultPath -Encoding UTF8
W ("检查项：" + (($result.checks.Keys | ForEach-Object { "$_=$($result.checks[$_])" }) -join ' '))
W ("结果：" + $(if ($failed.Count -eq 0) { '深水区测试 全部通过' } else { '失败项 ' + ($failed -join ', ') }))
W "e2e-deep-r2-done"
