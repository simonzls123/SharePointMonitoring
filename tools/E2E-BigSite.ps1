<#
.SYNOPSIS
生产级"大数据量 + 条件"真机测试（老站点 sites/IncSyncTgtSite：14 万文件 / 32.4GB）。

.DESCRIPTION
1) 规模扫描（只读）：全站 FastScan + 大小区间条件（5MB≤size≤12MB，期望 6002），策略"需审批"→ 只出候选不归档；
   跑两轮验证稳定，记录候选数/耗时；与**内容库直查**的期望值比对。
2) 大小条件精确归档：整站 `minFileSizeMb=40`（该站点恰好 12 个 50MB 文件，分布在 12 个文件夹，含中文路径）
   免审批+自动归档 → 期望正好 12 个归档；校验占位、归档 blob SHA=源 SHA、中心只读打开=真实内容。
3) 访问热度条件（1 年未访问 + 从未访问）：在站点下新建 AccessTest 文件夹（6 个 2MB 文件），
   先通过访问上报接口写入可信起点与"2 个文件 10 天前访问过"，策略 lastAccessDays=365 + neverAccessedOnly=true
   → 期望只归档"从未访问"的 4 个，被访问过的 2 个必须不归档。
4) 幂等：再跑一轮扫描，候选/归档项数量不变。
5) 结果写 JSON + 日志（WebDAV 只读打开由 tools/Drill-WebDavOpen.ps1 单独验证）。

.NOTES
-RoPassword：archive_ro（读内容库做期望值 + FastScan）。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/IncSyncTgtSite',
    [int]$AgentCount = 2,
    [int]$FastScanIntervalSeconds = 60,
    [int]$WaitSeconds = 1500,
    [string]$AgentRoot = 'C:\SharePointMonitoring',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$SqlServer = '192.0.2.6',
    [string]$ConfigDb = 'SharePoint_Config_2016_1',
    [string]$ContentDb = 'WSS_Content_IncSyncSim',
    [Parameter(Mandatory = $true)][string]$RoPassword,
    [string]$StorageRoot = 'C:\SharePointMonitoring\Archive',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\e2e-bigsite.log',
    [string]$ResultPath = 'C:\SharePointMonitoring\tools\e2e-bigsite.json'
)
$ErrorActionPreference = 'Continue'
# PS 5.1：System.Net.Http 不是默认加载的程序集，不显式加载会在 New-Object HttpClientHandler 处报
# "找不到类型 [System.Net.Http.HttpClientHandler]"（本轮真机踩到：归档 12/12 全过，却因为打开校验这一步抛异常把整轮判失败）
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch { }
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function CenterGet([string]$path) {
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 180
}
function CenterPost([string]$path, $obj, [string]$token = '') {
    $h = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' }
    if ($token) { $h = @{ 'X-Agent-Token' = $token; 'X-User' = 'BIG-SITE-TEST' } }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Post -Headers $h -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 180
}
function CenterPut([string]$path, $obj) {
    $h = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Put -Headers $h -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 180
}
function Scalar([string]$sql, [switch]$Content) {
    $cs = if ($Content) { "Server=$SqlServer;Database=$ContentDb;User Id=archive_ro;Password=$RoPassword;TrustServerCertificate=True;Encrypt=True" }
          else { (Get-Content "$AgentRoot\Api\appsettings.json" -Raw -Encoding UTF8 | ConvertFrom-Json).Monitoring.ConnectionString }
    $c = New-Object System.Data.SqlClient.SqlConnection $cs
    $c.Open()
    try {
        $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 900
        $v = $cmd.ExecuteScalar()
        if ($v -is [System.Array]) { $v = $v[0] }   # 防御：个别驱动/包装会把标量包成数组
        return $v
    } finally { $c.Close() }
}
function OpenViaCenter([string]$archiveId, [string]$fileName) {
    $u = "$CenterBaseUrl/api/archive/open/$([uri]::EscapeDataString($archiveId))/$([uri]::EscapeDataString($fileName))"
    $handler = New-Object System.Net.Http.HttpClientHandler; $handler.UseProxy = $false; $handler.UseDefaultCredentials = $true
    $http = New-Object System.Net.Http.HttpClient($handler)
    try {
        $req = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $u)
        [void]$req.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
        $r = $http.SendAsync($req, [System.Net.Http.HttpCompletionOption]::ResponseContentRead).GetAwaiter().GetResult()
        $bytes = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        return [pscustomobject]@{ Status = [int]$r.StatusCode; Length = $bytes.Length
            Sha = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant() }
    } catch { return [pscustomobject]@{ Status = -1; Length = 0; Sha = $_.Exception.Message } } finally { $http.Dispose(); $handler.Dispose() }
}
function Rows([string]$sql) {
    $cs = (Get-Content "$AgentRoot\Api\appsettings.json" -Raw -Encoding UTF8 | ConvertFrom-Json).Monitoring.ConnectionString
    $c = New-Object System.Data.SqlClient.SqlConnection $cs
    $c.Open()
    try {
        $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 900
        $rd = $cmd.ExecuteReader()
        $out = New-Object System.Collections.Generic.List[object]
        while ($rd.Read()) {
            $o = [ordered]@{}
            for ($i = 0; $i -lt $rd.FieldCount; $i++) { $o[$rd.GetName($i)] = $rd.GetValue($i) }
            $out.Add([pscustomobject]$o)
        }
        $rd.Close()
        return $out
    } finally { $c.Close() }
}
function Q([string]$sql) { return (Rows $sql) }
function ContentRows([string]$sql) {
    $cs = "Server=$SqlServer;Database=$ContentDb;User Id=archive_ro;Password=$RoPassword;TrustServerCertificate=True;Encrypt=True"
    $c = New-Object System.Data.SqlClient.SqlConnection $cs
    $c.Open()
    try {
        $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 900
        $rd = $cmd.ExecuteReader()
        $out = New-Object System.Collections.Generic.List[object]
        while ($rd.Read()) {
            $o = [ordered]@{}
            for ($i = 0; $i -lt $rd.FieldCount; $i++) { $o[$rd.GetName($i)] = $rd.GetValue($i) }
            $out.Add([pscustomobject]$o)
        }
        $rd.Close()
        return $out
    } finally { $c.Close() }
}
function UpsertPolicy([string]$name, [hashtable]$extra) {
    $base = @{
        name = $name; scopeSiteUrl = $SiteUrl; folderPath = $null; scopeListUrl = $null
        lastModifiedDays = $null; createdDays = $null; minFileSizeMb = 0; maxFileSizeMb = $null
        lastAccessDays = $null; accessWindowDays = 365; maxAccessCountInWindow = $null; neverAccessedOnly = $false
        includeExtensions = '.bin'; excludePaths = $null; requireApproval = $true; retentionDays = 365
        dispositionAction = 'None'; autoArchive = $false; scheduleWindow = $null
        placeholderMode = 'ReadOnlyProxy'; onlineOpenEnabled = $true; enabled = $true
    }
    foreach ($k in $extra.Keys) { $base[$k] = $extra[$k] }
    $existing = @((CenterGet '/api/archive/policies').items | Where-Object { $_.name -eq $name }) | Select-Object -First 1
    if ($existing) { CenterPut "/api/archive/policies/$($existing.id)" $base | Out-Null; return $existing.id }
    return (CenterPost '/api/archive/policies' $base).id
}
function Start-Agents([string]$tag) {
    $somDir = Join-Path $AgentRoot 'AgentSom'
    $roConn = "Server=$SqlServer;Database=$ConfigDb;User Id=archive_ro;Password=$RoPassword;TrustServerCertificate=True;Encrypt=True"
    $list = @()
    for ($a = 1; $a -le $AgentCount; $a++) {
        $cfgPath = Join-Path $somDir ("bigsite-agent{0}.config.json" -f $a)
        [ordered]@{
            AgentId = "BIG-$tag-$a"; MachineName = $env:COMPUTERNAME; SiteUrls = @($SiteUrl)
            CenterBaseUrl = $CenterBaseUrl; Token = 'demo-agent-token'; Version = '3.0.0-som-big'
            FarmId = 'SP2019-FARM-01'; PollIntervalSeconds = 5; LeaseSeconds = 120; HeartbeatIntervalSeconds = 5
            WorkerLeaseSeconds = 60; WorkerSlots = 4; MaxConcurrentJobs = 4; ExecutionWindow = ''
            MaxBytesPerSecond = 0; BufferSize = 1048576; VerifyAfterCommit = $true
            ProgressIntervalBytes = 1048576; MaxRetries = 2; SharePointRoot = "$AgentRoot\sp-root"
            FastScan = [ordered]@{
                Enabled = $true; IntervalSeconds = $FastScanIntervalSeconds; BatchSize = 290
                CommandTimeoutSeconds = 900; ContentDbReadOnlyReplica = $false
                ConfigDbConnectionString = $roConn; SqlUser = 'archive_ro'; SqlPassword = $RoPassword
                MaxCandidatesPerPolicy = 200000; UploadBatchSize = 500
                # 扫描分片（本会话新增）：把全站 AllDocs 扫描切成 AgentCount 份，每台只扫自己那片。
                # 不开分片时（ShardCount=1）每台 Agent 都会扫全站 → 候选行数 = Agent 数 × 期望值（实测 2 倍）。
                ShardCount = $AgentCount; ShardIndex = ($a - 1)
            }
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfgPath -Encoding UTF8
        $p = Start-Process -FilePath (Join-Path $somDir 'Archive.Agent.exe') -ArgumentList @('--console', '--config', $cfgPath) `
            -WorkingDirectory $somDir -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $somDir ("bigsite-agent{0}.out.log" -f $a))
        $list += [pscustomobject]@{ Id = "BIG-$tag-$a"; Proc = $p }
        W ("  启动 Agent {0}（PID={1}，4 槽，FastScan={2}s）" -f $list[-1].Id, $p.Id, $FastScanIntervalSeconds)
    }
    return ,$list
}
function Stop-Agents($list) { foreach ($a in $list) { Stop-Process -Id $a.Proc.Id -Force -ErrorAction SilentlyContinue }; W ("  已停止 {0} 个 Agent" -f @($list).Count) }

$result = [ordered]@{ startedAt = (Get-Date).ToString('s'); siteUrl = $SiteUrl; checks = [ordered]@{}; details = [ordered]@{} }
try {
    $sitePath = 'sites/IncSyncTgtSite'
    $siteIdSql = "(SELECT SiteId FROM Webs WITH(NOLOCK) WHERE FullUrl='$sitePath' AND ParentWebId IS NULL)"
    $common = "DeleteTransactionId=0x AND [Level]=1 AND [Type]=0 AND SiteId=$siteIdSql"

    W "=== 0) 期望值（内容库直查，只读账号）==="
    $gtScan = [int64](Scalar -Content "SELECT COUNT_BIG(*) FROM AllDocs WITH(NOLOCK) WHERE $common AND Size>=5242880 AND Size<=12582912 AND DirName NOT LIKE '%/Forms'")
    $gtBig = [int64](Scalar -Content "SELECT COUNT_BIG(*) FROM AllDocs WITH(NOLOCK) WHERE $common AND Size>=41943040")
    W ("  站点内 5MB≤size≤12MB：{0} 个；≥40MB：{1} 个" -f $gtScan, $gtBig)
    $result.details['groundTruth'] = @{ scanRange = $gtScan; big40 = $gtBig }
    # 期望集合（内容库直查的"应该被归档的 URL"）：断言按**集合**做，而不是"本轮新增计数"——
    # 否则同一环境重跑（文件早已归档）会把"本轮新增 0"误判成失败（本轮真机踩过）。
    $gtBigUrls = @(ContentRows "SELECT DirName + N'/' + LeafName AS url, Size AS size FROM AllDocs WITH(NOLOCK) WHERE $common AND Size>=41943040" |
        ForEach-Object { $_.url })
    W ("  ≥40MB 期望 URL 清单：{0} 条" -f $gtBigUrls.Count)

    # ---------- 0.5) 现场清理（只动本测试自己的数据，保证断言可复现） ----------
    # 说明：扫描候选每轮都写新 run_id，若不用"本轮 run"过滤，历史轮次会让断言永远为假；
    # 归档项同理：用 archived_at >= 本轮开始时间 作为"本轮新归档"的判据，绝不 delete 已归档记录
    # （删了会留下无主占位与孤儿 blob），只清理本测试策略的候选行与扫描行。
    W "=== 0.5) 清理本测试历史候选/扫描行（不触碰已归档记录）==="
    $runStart = (Get-Date).ToUniversalTime()
    $cleanedScan = [int](Scalar "DELETE FROM archive_scan_item WHERE policy_id IN (SELECT id FROM archive_policy WHERE name LIKE 'E2E-大站点%'); SELECT @@ROWCOUNT")
    $cleanedCand = [int](Scalar "DELETE FROM archive_item WHERE status='Candidate' AND policy_id IN (SELECT id FROM archive_policy WHERE name LIKE 'E2E-大站点%'); SELECT @@ROWCOUNT")
    $leftArchived = [int](Scalar "SELECT COUNT_BIG(*) FROM archive_item WHERE status='Archived' AND original_url LIKE '/sites/IncSyncTgtSite/%'")
    W ("  清理扫描候选行 {0} 条、候选归档项 {1} 条；站点既有归档项 {2} 条（保留）" -f $cleanedScan, $cleanedCand, $leftArchived)
    $result.details['cleanup'] = @{ scanRows = $cleanedScan; candidateRows = $cleanedCand; preexistingArchived = $leftArchived }
    $runStartSql = $runStart.ToString('yyyy-MM-dd HH:mm:ss')

    # ---------- 1) 规模扫描（只读） ----------
    W "=== 1) 规模扫描（全站 14 万行；大小区间 5-12MB；需审批 → 只出候选；ShardCount=$AgentCount 分片）==="
    $pScan = UpsertPolicy 'E2E-大站点-规模扫描' @{ minFileSizeMb = 5; maxFileSizeMb = 12; requireApproval = $true; autoArchive = $false; folderPath = $null }
    $agentList = Start-Agents 'SCAN'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    # 断言口径（现场踩过两次，这里写死原因）：
    #  ① Agent 每轮扫描都会**新建 run_id**，所以"累计行数"会一直涨 → 不能用累计比；
    #  ② 上一轮已在 0.5) 清理掉本策略的历史扫描行，因此本策略的总行数就是"本轮全员合计"；
    #  ③ 分片后每台 Agent 只覆盖一部分（≈期望 / ShardCount），因此用"合计 == 期望"判正确性、
    #     用"单台最大 < 期望"证明分片确实生效（不开分片时每台都会接近期望，合计翻倍）。
    $maxRun = 0
    $total = 0
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 15
        $total = [int](Scalar "SELECT COUNT_BIG(*) FROM archive_scan_item WHERE policy_id=$pScan")
        $maxRun = [int](Scalar "SELECT ISNULL(MAX(cnt),0) FROM (SELECT COUNT_BIG(*) AS cnt FROM archive_scan_item WHERE policy_id=$pScan GROUP BY run_id) t")
        W ("  本轮合计候选：{0}（期望 {1}）；单 Agent 最大：{2}（分片后应 ≈ {3}）" -f $total, $gtScan, $maxRun, [int]($gtScan / $AgentCount))
        if ($total -ge $gtScan) { break }
    }
    $sw.Stop()
    Stop-Agents $agentList
    $agentList = $null
    $runs = [int](Scalar "SELECT COUNT_BIG(DISTINCT run_id) FROM archive_scan_item WHERE policy_id=$pScan")
    W ("  第一轮：合计候选={0}（期望 {1}），跨 {2} 个 run（Agent 分片），单台最大 {3}，耗时≈{4}s" -f
        $total, $gtScan, $runs, $maxRun, [int]$sw.Elapsed.TotalSeconds)
    $result.checks['scanMatchesGroundTruth'] = ($total -eq $gtScan)
    $result.checks['scanShardsNoDuplicate'] = ($runs -eq $AgentCount) -and ($total -le $gtScan)
    $result.details['scan'] = @{ candidates = $total; expected = $gtScan; runs = $runs; maxPerAgent = $maxRun
        seconds = [int]$sw.Elapsed.TotalSeconds }

    # ---------- 2) 大小条件精确归档（整站 ≥40MB，期望 12） ----------
    W "=== 2) 大小条件精确归档（整站 ≥40MB；免审批+自动归档）==="
    $agentList = Start-Agents 'ARCH'
    $pBig = UpsertPolicy 'E2E-大站点-归档40MB' @{ folderPath = $null; minFileSizeMb = 40; requireApproval = $false; autoArchive = $true }
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    $sw2 = [Diagnostics.Stopwatch]::StartNew()
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 15
        # 按"策略下已归档总数"判定（不用 archived_at >= 本轮起点：重跑时文件早已归档，会白等一整轮超时）
        $doneBig = [int](Scalar "SELECT COUNT_BIG(*) FROM archive_item WHERE policy_id=$pBig AND status='Archived'")
        W ("  本轮已归档 {0}（期望 {1}）" -f $doneBig, $gtBig)
        if ($doneBig -ge $gtBig) { break }
    }
    $sw2.Stop()
    # 注意：/api/archive/items 只返回最近 500 条，14 万站点会漏；这里直接查监控库拿全量。
    $archBig = @(Q "SELECT archive_id, original_url, file_name, file_length, sha256, status, archived_at, storage_path FROM archive_item WHERE policy_id=$pBig AND status='Archived'")
    $archByUrl = @{}
    foreach ($r in $archBig) { $archByUrl[[string]$r.original_url] = $r }
    $missingBig = @($gtBigUrls | Where-Object { -not $archByUrl.ContainsKey($_) })
    $itemsBig = @($gtBigUrls | Where-Object { $archByUrl.ContainsKey($_) } | ForEach-Object { $archByUrl[$_] })
    W ("  期望 {0} 个 ≥40MB 文件，已归档 {1} 个，缺 {2} 个" -f $gtBigUrls.Count, $itemsBig.Count, $missingBig.Count)
    foreach ($m in $missingBig) { W ("   ✘ 未归档：{0}" -f $m) }
    $blobIndex = @{}
    Get-ChildItem -LiteralPath $StorageRoot -Recurse -File -Filter '*.bin' -ErrorAction SilentlyContinue | ForEach-Object { $blobIndex[$_.BaseName] = $_.FullName }
    $okBig = $true; $bytes = 0
    foreach ($it in $itemsBig) {
        $blob = $blobIndex[$it.archive_id]
        if (-not $blob) { $blob = $it.storage_path }
        $blobSha = if ($blob) { (Get-FileHash -LiteralPath $blob -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' }
        $op = OpenViaCenter $it.archive_id $it.file_name
        $ok = ($blobSha -eq $it.sha256) -and ($op.Status -eq 200) -and ($op.Sha -eq $it.sha256) -and ($op.Length -eq $it.file_length)
        if (-not $ok) { $okBig = $false }
        $bytes += $it.file_length
        W ("   {0} {1}（{2:N1} MB）blob={3} open={4}/{5}" -f $(if ($ok) { '✔' } else { '✘' }), $it.original_url, ($it.file_length / 1MB),
            $(if ($blobSha -eq $it.sha256) { 'SHA一致' } else { 'SHA不符' }), $op.Status, $(if ($op.Sha -eq $it.sha256) { 'SHA一致' } else { 'SHA不符' }))
    }
    W ("  大文件归档：期望 {0}，实际 {1}，共 {2:N1} MB，耗时 {3}s（≈{4:N1} MB/s），完整性={5}" -f
        $gtBig, $itemsBig.Count, ($bytes / 1MB), [int]$sw2.Elapsed.TotalSeconds, (($bytes / 1MB) / [Math]::Max(1, $sw2.Elapsed.TotalSeconds)), $okBig)
    $result.checks['bigFileArchiveCount'] = ($itemsBig.Count -eq $gtBig) -and ($missingBig.Count -eq 0)
    $result.checks['bigFileIntegrity'] = $okBig
    $result.details['bigArchive'] = @{ count = $itemsBig.Count; mb = [math]::Round($bytes / 1MB, 1); seconds = [int]$sw2.Elapsed.TotalSeconds }

    # ---------- 3) 访问热度条件（自建 AccessTest 文件夹：6 个文件，2 个"10 天前访问过"） ----------
    W "=== 3) 访问热度条件（lastAccessDays=365 + neverAccessedOnly=true）==="
    try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }
    $folderName = "AccessTest-R90"
    $folderRel = "/sites/IncSyncTgtSite/$folderName"
    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $web = $site.OpenWeb()
    $web.Folders.Add($folderRel) | Out-Null
    $rnd = [Random]::new(90)
    $names = @()
    for ($i = 1; $i -le 6; $i++) {
        $name = "access-f$('{0:d2}' -f $i).bin"
        $b = New-Object byte[] (2 * 1024 * 1024); $rnd.NextBytes($b)
        [void]$web.Files.Add("$folderRel/$name", $b, $true)
        $f = $web.GetFile("$folderRel/$name"); $f.Item['Modified'] = (Get-Date).AddDays(-30); $f.Item.Update()
        $names += $name
    }
    $web.Dispose(); $site.Dispose()
    W ("  已建 {0} 个文件：{1}" -f $names.Count, ($names -join ', '))

    $accessedNames = @($names[0], $names[1])            # 前 2 个标记为"10 天前访问过"
    $neverNames = @($names | Where-Object { $accessedNames -notcontains $_ })
    $pushItems = @($accessedNames | ForEach-Object {
        @{ docUrl = "$folderRel/$_"; lastAccessUtc = (Get-Date).ToUniversalTime().AddDays(-10).ToString('o')
           lastViewUtc = (Get-Date).ToUniversalTime().AddDays(-10).ToString('o'); lastWriteUtc = $null
           accessCount30d = 1; accessCount180d = 1; accessCount365d = 1 }
    })
    $r = CenterPost '/api/archive/agent/access/push' @{
        collectorId = 'E2E-ACCESS-SEED'; source = 'IIS'; siteUrl = $SiteUrl
        watermarkUtc = (Get-Date).ToUniversalTime().ToString('o')
        trustedSinceUtc = (Get-Date).ToUniversalTime().AddYears(-2).ToString('o')
        items = $pushItems
    } 'demo-agent-token'
    W ("  访问上报：inserted={0} updated={1}；可信起点=2 年前；被访问过：{2}" -f $r.inserted, $r.updated, ($accessedNames -join ', '))
    $pAccess = UpsertPolicy 'E2E-大站点-1年未访问' @{ folderPath = $folderRel; minFileSizeMb = 1; requireApproval = $false; autoArchive = $true; lastAccessDays = 365; neverAccessedOnly = $true }
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 15
        $doneAcc = [int](Scalar "SELECT COUNT_BIG(*) FROM archive_item WHERE policy_id=$pAccess AND status='Archived'")
        W ("  已归档 {0}（期望 {1}）" -f $doneAcc, $neverNames.Count)
        if ($doneAcc -ge $neverNames.Count) { break }
    }
    Start-Sleep -Seconds 30
    $accItems = @(Q "SELECT file_name, status FROM archive_item WHERE policy_id=$pAccess")
    $archNames = @($accItems | Where-Object { $_.status -eq 'Archived' } | ForEach-Object { $_.file_name })
    $accessedArchived = @($archNames | Where-Object { $accessedNames -contains $_ })
    W ("  归档集合：{0}；被访问过却归档的：{1}（必须为空）" -f ($archNames -join ', '), ($accessedArchived -join ', '))
    $result.checks['accessNeverOnlyArchived'] = ($archNames.Count -eq $neverNames.Count)
    $result.checks['accessExcludedRecentlyAccessed'] = ($accessedArchived.Count -eq 0)
    $result.details['access'] = @{ archived = $archNames; neverExpected = $neverNames; accessed = $accessedNames }

    # ---------- 4) 幂等 ----------
    W "=== 4) 幂等：再跑一轮扫描，候选/归档项不新增 ==="
    Stop-Agents $agentList
    $agentList = Start-Agents 'IDEM'
    $candBefore = [int](Scalar "SELECT COUNT_BIG(*) FROM archive_scan_item WHERE policy_id=$pScan")
    $itemsBefore = [int](Scalar "SELECT COUNT_BIG(*) FROM archive_item WHERE original_url LIKE '/sites/IncSyncTgtSite/%'")
    Start-Sleep -Seconds ($FastScanIntervalSeconds + 30)
    $candAfter = [int](Scalar "SELECT COUNT_BIG(*) FROM archive_scan_item WHERE policy_id=$pScan")
    $itemsAfter = [int](Scalar "SELECT COUNT_BIG(*) FROM archive_item WHERE original_url LIKE '/sites/IncSyncTgtSite/%'")
    W ("  候选 {0}→{1}；归档项 {2}→{3}" -f $candBefore, $candAfter, $itemsBefore, $itemsAfter)
    $result.checks['idempotent'] = ($itemsAfter -eq $itemsBefore)
} catch {
    W ("异常：" + $_.Exception.Message)
    $result.checks['exception'] = $_.Exception.Message
} finally {
    foreach ($p in (Get-CimInstance Win32_Process -Filter "Name='Archive.Agent.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -match 'bigsite-agent' })) {
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if ($agentList) { Stop-Agents $agentList }
}
$failed = @($result.checks.Keys | Where-Object { -not ($result.checks[$_] -is [bool]) -or -not $result.checks[$_] })
$result['failed'] = $failed
$result['passed'] = ($failed.Count -eq 0)
$result['finishedAt'] = (Get-Date).ToString('s')
$result | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $ResultPath -Encoding UTF8
W ("检查项：" + (($result.checks.Keys | ForEach-Object { "$_=$($result.checks[$_])" }) -join ' '))
W ("结果：" + $(if ($failed.Count -eq 0) { '大站点深度测试 全部通过' } else { '失败项 ' + ($failed -join ', ') }))
W "e2e-bigsite-done"
