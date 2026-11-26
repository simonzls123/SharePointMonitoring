<#
.SYNOPSIS
生产级真机端到端演练（一轮）：真实 SharePoint 文件 → SOM 版 Agent 归档 → 原名占位 → 只读打开 → 还原 → 幂等 → 并发/故障续领。

.DESCRIPTION
在 SharePoint 服务器本地执行（计划任务投送）。一轮覆盖：
  1) SOM 在指定文档库建 N 个随机内容文件（记录 SHA256/长度）；
  2) 中心建/复用"免审批 + 自动归档"策略（范围=该文件夹，扩展名 .bin）；
  3) 启动 M 个 SOM 版 Agent（FastScan 开、走只读账号 archive_ro）→ 扫描 → SOM 复核 → 入队 → 归档（读源/SHA/存储/占位/删源）；
  4) 完成判定用 **SP 真实状态**（SOM 读原位置，全部变占位且能解析出 ArchiveId/Sha256）；
  5) 校验：占位内容、归档 blob SHA、archive_item 状态与 SHA、中心只读打开返回真实内容；
  6) 幂等：再等一个扫描周期后，DB 里该文件夹的归档项数不变、每个 archiveId 只成功一次（无重复执行）；
  7) 抽样按 Overwrite 原位还原，SOM 校验内容与源一致；
  8) 可选故障注入：-KillFirstAgentAfterSeconds>0 时中途杀 1 号 Agent，验证任务被续领后仍全部完成。
结果写 JSON + 日志，便于多轮汇总。

.NOTES
只读账号口令经参数传入（不落仓库）。
#>
[CmdletBinding()]
param(
    [int]$Round = 1,
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryUrl = '/sites/ArchTest01/Shared Documents',
    [string]$FolderName = '',
    [int]$FileCount = 6,
    [int]$FileSizeKb = 64,
    [int]$Agents = 2,
    [int]$KillFirstAgentAfterSeconds = 0,
    [int]$FastScanIntervalSeconds = 60,
    [int]$WaitSeconds = 900,
    [string]$AgentRoot = 'C:\SharePointMonitoring',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$SqlServer = '192.0.2.6',
    [string]$ConfigDb = 'SharePoint_Config_2016_1',
    [string]$RoUser = 'archive_ro',
    [string]$RoPassword = '',
    [string]$StorageRoot = 'C:\SharePointMonitoring\Archive',
    [switch]$KeepAgentsRunning,
    [string]$LogPath = '',
    [string]$ResultPath = ''
)
$ErrorActionPreference = 'Continue'
if (-not $FolderName) { $FolderName = "e2e-r$Round" }
if (-not $LogPath) { $LogPath = "$AgentRoot\tools\e2e-real-r$Round.log" }
if (-not $ResultPath) { $ResultPath = "$AgentRoot\tools\e2e-real-r$Round.json" }
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function CenterGet([string]$path) {
    $h = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' }
    return Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Headers $h -TimeoutSec 60
}
function CenterPost([string]$path, $obj) {
    $h = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' }
    # 必须按 UTF-8 字节发送：PowerShell 5.1 用字符串 Body 会按 ISO-8859-1 编码，中文策略名到中心会变 "????"，
    # 导致后续按名字复用策略失败、每轮重复建策略（现场实测）。
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 6))
    return Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Post -Headers $h -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 60
}
function CenterPut([string]$path, $obj) {
    $h = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 6))
    return Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Put -Headers $h -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 60
}
function Conn {
    $cs = (Get-Content "$AgentRoot\Api\appsettings.json" -Raw -Encoding UTF8 | ConvertFrom-Json).Monitoring.ConnectionString
    $c = New-Object System.Data.SqlClient.SqlConnection $cs
    $c.Open(); return $c
}
function Query([string]$sql) {
    $c = Conn
    try { $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 120; return $cmd.ExecuteScalar() }
    finally { $c.Close() }
}
function ReadPlaceholder($spFile) {
    # 归档执行会"建占位 → 删源"，轮询时可能正好撞上删源瞬间：OpenBinary 会抛，这里按"尚未就绪"处理继续等
    try {
        if (-not $spFile.Exists) { return $null }
        $bytes = $spFile.OpenBinary()
    } catch { return $null }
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
    }
    return [pscustomobject]$o
}
function OpenViaCenter([string]$archiveId, [string]$fileName, [long]$maxFullDownloadBytes = 8388608) {
    # 必须用 HttpClient（流式、ResponseHeadersRead）：PowerShell 5.1 的 Invoke-WebRequest 会按 Content-Length
    # 预分配缓冲区，对 200MB 归档直接抛"数组维度超过了支持的范围"（现场实测），属脚本侧限制而非产品问题。
    $u = "$CenterBaseUrl/api/archive/open/$([uri]::EscapeDataString($archiveId))/$([uri]::EscapeDataString($fileName))"
    $handler = New-Object System.Net.Http.HttpClientHandler
    $handler.UseProxy = $false
    $handler.UseDefaultCredentials = $true
    $http = New-Object System.Net.Http.HttpClient($handler)
    try {
        $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Head, $u)
        [void]$req.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
        $resp = $http.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
        $len = 0; if ($resp.Content.Headers.ContentLength) { $len = [int64]$resp.Content.Headers.ContentLength }
        $ro = if ($resp.Headers.Contains('X-Archive-ReadOnly')) { ($resp.Headers.GetValues('X-Archive-ReadOnly') | Select-Object -First 1) } else { '' }
        $status = [int]$resp.StatusCode
        if ($len -gt $maxFullDownloadBytes) {
            $rq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $u)
            [void]$rq.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
            [void]$rq.Headers.TryAddWithoutValidation('Range', 'bytes=0-1048575')
            $rr = $http.SendAsync($rq, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead).GetAwaiter().GetResult()
            $rl = if ($rr.Content.Headers.ContentLength) { [int64]$rr.Content.Headers.ContentLength } else { 0 }
            return [pscustomobject]@{ Status = $status; Length = $len; Sha256 = ''; ReadOnly = $ro; RangeStatus = [int]$rr.StatusCode; RangeLength = $rl }
        }
        $gq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $u)
        # 漏这个头中心会按匿名返回 401（现场实测）
        [void]$gq.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
        $r = $http.SendAsync($gq, [System.Net.Http.HttpCompletionOption]::ResponseContentRead).GetAwaiter().GetResult()
        $bytes = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        return [pscustomobject]@{ Status = [int]$r.StatusCode; Length = $bytes.Length
            Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant()
            ReadOnly = $ro; RangeStatus = 0; RangeLength = 0 }
    } catch {
        return [pscustomobject]@{ Status = -1; Length = 0; Sha256 = ''; ReadOnly = $_.Exception.Message; RangeStatus = 0; RangeLength = 0 }
    } finally { $http.Dispose(); $handler.Dispose() }
}

try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
$agentList = @()
$result = [ordered]@{ round = $Round; folder = $FolderName; startedAt = (Get-Date).ToString('s'); files = @(); checks = [ordered]@{} }
try {
    $web = $site.OpenWeb()
    try {
        # ---------- 1) 准备测试文件 ----------
        $folderRel = ($LibraryUrl.TrimEnd('/') + '/' + $FolderName)
        $folder = $web.GetFolder($folderRel)
        if (-not $folder.Exists) { $folder = $web.Folders.Add($folderRel); W "1) 已建文件夹 $folderRel" } else { W "1) 文件夹已存在 $folderRel" }
        $expected = [ordered]@{}
        $rnd = [Random]::new($Round * 1000 + 7)
        for ($i = 1; $i -le $FileCount; $i++) {
            $name = "e2e-r$Round-f$('{0:d2}' -f $i).bin"
            $bytes = New-Object byte[] ($FileSizeKb * 1024)
            $rnd.NextBytes($bytes)
            $expected[$name] = [pscustomobject]@{
                Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant()
                Length = $bytes.Length
            }
            [void]$web.Files.Add("$folderRel/$name", $bytes, $true)
            # 关键：PRD R2 有"近期修改保护"（Agent 侧 RecentModifyGuardDays=7，硬编码）——刚建的文件会被保护性排除。
            # 生产级测试要归档的是"冷数据"，因此把修改时间回填到 30 天前（否则候选恒为 0）。
            $f = $web.GetFile("$folderRel/$name")
            if ($f.Exists) {
                $f.Item['Modified'] = (Get-Date).AddDays(-30)
                $f.Item.Update()
            }
        }
        W ("   已写入 {0} 个文件（每个 {1} KB，随机内容；修改时间回填 30 天前）" -f $FileCount, $FileSizeKb)
        $result.checks['filesCreated'] = ($expected.Count -eq $FileCount)

        # ---------- 2) 策略 ----------
        $policyName = "E2E-真实测试-R$Round"
        $policies = CenterGet '/api/archive/policies'
        $policy = @($policies.items | Where-Object { $_.name -eq $policyName }) | Select-Object -First 1
        $payload = @{
            name = $policyName; scopeSiteUrl = $SiteUrl; folderPath = $folderRel; scopeListUrl = $null
            lastModifiedDays = $null; createdDays = $null; minFileSizeMb = 0; maxFileSizeMb = $null
            lastAccessDays = $null; accessWindowDays = 365; maxAccessCountInWindow = $null; neverAccessedOnly = $false
            includeExtensions = '.bin'; excludePaths = $null; requireApproval = $false; retentionDays = 365
            dispositionAction = 'None'; autoArchive = $true; scheduleWindow = $null
            placeholderMode = 'ReadOnlyProxy'; onlineOpenEnabled = $true; enabled = $true
        }
        # 注意：更新策略是 PUT（不是 POST），用错会得到 405 Method Not Allowed（现场实测）
        if ($policy) { CenterPut "/api/archive/policies/$($policy.id)" $payload | Out-Null; $policyId = $policy.id; W "2) 复用策略 id=$policyId" }
        else { $created = CenterPost '/api/archive/policies' $payload; $policyId = $created.id; W "2) 新建策略 id=$policyId（免审批+自动归档，范围=$folderRel）" }
        $result.policyId = $policyId

        # ---------- 3) 启动 SOM Agent ----------
        $somDir = Join-Path $AgentRoot 'AgentSom'
        if (-not (Test-Path (Join-Path $somDir 'Archive.Agent.exe'))) { throw "缺少 SOM 版 Agent：$somDir" }
        $roConn = "Server=$SqlServer;Database=$ConfigDb;User Id=$RoUser;Password=$RoPassword;TrustServerCertificate=True;Encrypt=True"
        for ($a = 1; $a -le $Agents; $a++) {
            $cfgPath = Join-Path $somDir ("e2e-agent{0}.config.json" -f $a)
            [ordered]@{
                AgentId = "E2E-AGENT-R$Round-$a"; MachineName = $env:COMPUTERNAME; SiteUrls = @($SiteUrl)
                CenterBaseUrl = $CenterBaseUrl; Token = 'demo-agent-token'; Version = '3.0.0-som-e2e'
                FarmId = 'SP2019-FARM-01'; PollIntervalSeconds = 5; LeaseSeconds = 120; HeartbeatIntervalSeconds = 5
                WorkerLeaseSeconds = 60; WorkerSlots = 2; MaxConcurrentJobs = 2; ExecutionWindow = ''
                MaxBytesPerSecond = 0; BufferSize = 1048576; VerifyAfterCommit = $true
                ProgressIntervalBytes = 1048576; MaxRetries = 3; SharePointRoot = "$AgentRoot\sp-root"
                FastScan = [ordered]@{
                    Enabled = $true; IntervalSeconds = $FastScanIntervalSeconds; BatchSize = 290
                    CommandTimeoutSeconds = 600; ContentDbReadOnlyReplica = $false
                    ConfigDbConnectionString = $roConn; SqlUser = $RoUser; SqlPassword = $RoPassword
                    MaxCandidatesPerPolicy = 5000; UploadBatchSize = 500
                }
            } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfgPath -Encoding UTF8
            $p = Start-Process -FilePath (Join-Path $somDir 'Archive.Agent.exe') -ArgumentList @('--console', '--config', $cfgPath) `
                -WorkingDirectory $somDir -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $somDir ("e2e-agent{0}.out.log" -f $a))
            $agentList += [pscustomobject]@{ Index = $a; Id = "E2E-AGENT-R$Round-$a"; Proc = $p }
            W ("3) 启动 Agent {0}（PID={1}，FastScan={2}s，只读账号={3}）" -f $agentList[-1].Id, $p.Id, $FastScanIntervalSeconds, $RoUser)
        }
        $result.checks['agentsStarted'] = ($agentList.Count -eq $Agents)

        if ($KillFirstAgentAfterSeconds -gt 0) {
            # 故障注入要"杀持有者"才有意义：先等某台 Agent 真正领到任务（archive_job.lease_owner），再杀它
            Start-Sleep -Seconds $KillFirstAgentAfterSeconds
            $owner = ''
            $deadlineKill = (Get-Date).AddSeconds(120)
            while ((Get-Date) -lt $deadlineKill -and -not $owner) {
                # 只认本轮文件夹里的 Running 任务（否则会拿到上一轮遗留的 owner）
                $owner = (Query ("SELECT TOP 1 j.lease_owner FROM archive_job j JOIN archive_item i ON i.archive_id=j.archive_id " +
                                 "WHERE j.status='Running' AND i.original_url LIKE '%/$FolderName/%'")) | Out-String
                $owner = $owner.Trim()
                if (-not $owner) { Start-Sleep -Seconds 3 }
            }
            $victim = @($agentList | Where-Object { $_.Id -eq $owner }) | Select-Object -First 1
            if (-not $victim) { $victim = $agentList[0]; W ("3b) 未捕捉到 Running 任务持有者（owner='{0}'），改杀 {1}" -f $owner, $victim.Id) }
            else { W ("3b) 故障注入：杀持有者 {0}（PID={1}）" -f $victim.Id, $victim.Proc.Id) }
            Stop-Process -Id $victim.Proc.Id -Force -ErrorAction SilentlyContinue
            $result.checks['killInjected'] = $true
        }

        # ---------- 4) 等待全部变成占位（用 SP 真实状态判定） ----------
        $deadline = (Get-Date).AddSeconds($WaitSeconds)
        $placeholders = [ordered]@{}
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 10
            $placeholders = [ordered]@{}
            foreach ($name in $expected.Keys) {
                $ph = ReadPlaceholder $web.GetFile("$folderRel/$name")
                if ($ph) { $placeholders[$name] = $ph }
            }
            $dbCount = Query ("SELECT COUNT(*) FROM archive_item WHERE original_url LIKE '%/$FolderName/%'")
            W ("   进行中：占位 {0}/{1}，DB 归档项 {2}" -f $placeholders.Count, $FileCount, $dbCount)
            if ($placeholders.Count -ge $FileCount) { break }
        }
        $result.checks['allArchived'] = ($placeholders.Count -ge $FileCount)

        # ---------- 5) 完整性 + 只读打开 + 无重复执行 ----------
        $blobIndex = @{}
        Get-ChildItem -LiteralPath $StorageRoot -Recurse -File -Filter '*.bin' -ErrorAction SilentlyContinue |
            ForEach-Object { $blobIndex[$_.BaseName] = $_.FullName }
        $integrity = $true; $openOk = $true; $noDup = $true
        foreach ($name in $expected.Keys) {
            $exp = $expected[$name]
            $ph = $placeholders[$name]
            if (-not $ph) { W ("   ✘ {0} 未变占位" -f $name); $integrity = $false; continue }
            $item = CenterGet ("/api/archive/items/" + [uri]::EscapeDataString($ph.ArchiveId))
            $blobPath = $blobIndex[$ph.ArchiveId]
            $blobSha = if ($blobPath) { (Get-FileHash -LiteralPath $blobPath -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' }
            $op = OpenViaCenter $ph.ArchiveId $name
            $execCount = Query ("SELECT COUNT(*) FROM archive_event WHERE archive_id='" + $ph.ArchiveId + "' AND event_type IN ('Completed','Archived')")
            $row = [ordered]@{
                file = $name; archiveId = $ph.ArchiveId; placeholderLength = $ph.Length
                expectedSha = $exp.Sha256; itemStatus = $item.status; itemSha = $item.sha256
                blobFound = [bool]$blobPath; blobSha = $blobSha
                openStatus = $op.Status; openLength = $op.Length; openSha = $op.Sha256; openReadOnly = $op.ReadOnly
                openRangeStatus = $op.RangeStatus; execEvents = $execCount
            }
            # 小文件：整文件 SHA 必须等于源；大文件：HEAD 200 + 长度一致 + Range 206（内容 SHA 已由归档 blob 侧校验）
            $openContentOk = if ($op.Sha256) { $op.Sha256 -eq $exp.Sha256 } else { ($op.RangeStatus -eq 206 -and $op.Length -eq $exp.Length) }
            $ok = ($item.status -eq 'Archived' -and $item.sha256 -eq $exp.Sha256 -and $blobSha -eq $exp.Sha256 -and
                   $op.Status -eq 200 -and $openContentOk -and $execCount -eq 1)
            $row['ok'] = $ok
            if (-not $ok) { $integrity = $false }
            if ($op.Status -ne 200 -or -not $openContentOk) { $openOk = $false }
            if ($execCount -ne 1) { $noDup = $false }
            $result.files += $row
            $openDesc = if ($op.Sha256) { $(if ($op.Sha256 -eq $exp.Sha256) { 'SHA一致' } else { 'SHA不符' }) }
                        else { $(if ($op.RangeStatus -eq 206) { "大文件HEAD/Range OK($($op.Length)B)" } else { '大文件Range失败' }) }
            W ("   {0} {1}：item={2} blob={3} open={4}/{5} exec={6}" -f $(if ($ok) { '✔' } else { '✘' }), $name, $item.status,
                $(if ($blobPath) { 'ok' } else { '缺' }), $op.Status, $openDesc, $execCount)
        }
        $result.checks['integrity'] = $integrity
        $result.checks['readOnlyOpen'] = $openOk
        $result.checks['noDuplicateExecution'] = $noDup

        # ---------- 6) 幂等：再等一个扫描周期 ----------
        W ("6) 幂等校验：等 {0}s 再跑一轮扫描" -f ($FastScanIntervalSeconds + 25))
        Start-Sleep -Seconds ($FastScanIntervalSeconds + 25)
        $dbAfter = Query ("SELECT COUNT(*) FROM archive_item WHERE original_url LIKE '%/$FolderName/%'")
        $result.checks['idempotentNoNewItems'] = ($dbAfter -eq $FileCount)
        W ("   扫描后该文件夹归档项：{0}（期望 {1}）" -f $dbAfter, $FileCount)

        # ---------- 7) 抽样原位还原 ----------
        if ($result.files.Count -eq 0) {
            W '7) 跳过还原：没有已归档的样本（前置步骤失败）'
            $result.checks['restore'] = $false
            throw '没有可还原的样本（归档未完成）'
        }
        $sample = $result.files[0]
        $restore = CenterPost "/api/archive/items/$($sample.archiveId)/restore" @{ conflictMode = 'Overwrite' }
        W ("7) 发起还原 {0}（job={1}）" -f $sample.archiveId, $restore.jobId)
        $deadline = (Get-Date).AddSeconds(180); $status = ''
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 5
            $status = (CenterGet "/api/archive/items/$($sample.archiveId)").status
            if ($status -eq 'Restored' -or $status -eq 'RestoreFailed') { break }
        }
        # 用流式读取算哈希：OpenBinary() 对大文件（200MB）在 PS 里会因数组分配失败（现场实测）
        $rf = $web.GetFile("$folderRel/$($sample.file)")
        $rsha = ''
        if ($rf.Exists) {
            $st = $rf.OpenBinaryStream()
            try { $rsha = (Get-FileHash -InputStream $st -Algorithm SHA256).Hash.ToLowerInvariant() } finally { $st.Dispose() }
        }
        $result.checks['restore'] = ($status -eq 'Restored' -and $rsha -eq $sample.expectedSha)
        W ("   还原状态={0}，SP 内容 SHA 匹配={1}" -f $status, ($rsha -eq $sample.expectedSha))
    } finally { $web.Dispose() }
} catch {
    W ("异常：" + $_.Exception.Message)
    $result.checks['exception'] = $_.Exception.Message
} finally {
    if (-not $KeepAgentsRunning) {
        foreach ($a in $agentList) { Stop-Process -Id $a.Proc.Id -Force -ErrorAction SilentlyContinue }
        W ("9) 已停止 {0} 个 Agent" -f $agentList.Count)
    }
    try { $site.Dispose() } catch { }
}
$failed = @($result.checks.Keys | Where-Object { -not ($result.checks[$_] -is [bool]) -or -not $result.checks[$_] })
$result['failed'] = $failed
$result['passed'] = ($failed.Count -eq 0)
$result['finishedAt'] = (Get-Date).ToString('s')
$result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ResultPath -Encoding UTF8
W ("检查项：" + (($result.checks.Keys | ForEach-Object { "$_=$($result.checks[$_])" }) -join ' '))
W ("结果：" + $(if ($failed.Count -eq 0) { "第 $Round 轮 全部通过" } else { '失败项 ' + ($failed -join ', ') }))
W "e2e-real-round-done"
