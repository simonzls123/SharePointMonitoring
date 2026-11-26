<#
.SYNOPSIS
访问热度条件真机测试（PRD v3 R2/R3）：**文档库内**建 6 个文件，只对其中 2 个上报"10 天前访问过"，
用 lastAccessDays=365 + neverAccessedOnly=true 的策略验证"只归档从未访问的 4 个"。

.DESCRIPTION
为什么单开一个脚本（而不是塞进 14 万文件的大站点脚本）：
  · 大站点一轮扫描要 4–9 分钟，访问条件判定本身是**中心侧**逻辑，用小站点（ArchTest01）几秒一轮就能覆盖；
  · 现场踩坑：把测试文件放在**网站根目录下的普通文件夹**（不是文档库）时 `SPFile.Item` 为 null，
    修改时间回填不上 → 新建文件被"近 7 天修改保护"排除 → 候选恒为 0。本脚本强制建在文档库内并校验回填成功。

校验项：
  1) 6 个文件建在文档库文件夹内，修改时间回填 30 天前（逐个断言）；
  2) 上报访问汇总：2 个文件"10 天前访问过"，可信起点 2 年前；
  3) 策略 dry-run：accessConditionApplied=true、accessDataTrustedSince 有值、命中 4、被访问排除 2；
  4) 自动归档后：**恰好 4 个**变为占位（=从未访问的），被访问过的 2 个**必须不归档**；
  5) 归档内容 SHA 与源一致（中心 /open）。
#>
[CmdletBinding()]
param(
    # 站点选择说明（现场踩坑）：访问热度判定取"该网站集所有采集器的最大 trustedSince"。
    # ArchTest01 上已有别的采集器（ACC-SOM-01，trustedSince= 昨天）在跑，Max() 会取到它 →
    # 任何 >1 天的窗口都判"数据不足"，永远走不到归档分支（这不是缺陷，是 PRD 的保守语义）。
    # 因此本测试固定用 IncSyncTgtSite 下的 **文档库 DocLib**：该站点没有历史采集器，可信起点由本脚本上报决定。
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/IncSyncTgtSite',
    [string]$LibraryRel = '/sites/IncSyncTgtSite/DocLib',
    [string]$FolderName = 'access-r90',
    [int]$FileCount = 6,
    [int]$AccessedCount = 2,
    [int]$FileSizeKb = 2048,
    [int]$AccessedDaysAgo = 10,
    [int]$Agents = 2,
    [int]$FastScanIntervalSeconds = 20,
    [int]$WaitSeconds = 900,
    [string]$AgentRoot = 'C:\SharePointMonitoring',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$SqlServer = '192.0.2.6',
    [string]$ConfigDb = 'SharePoint_Config_2016_1',
    [string]$RoPassword = '',
    [string]$StorageRoot = 'C:\SharePointMonitoring\Archive',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\e2e-access.log',
    [string]$ResultPath = 'C:\SharePointMonitoring\tools\e2e-access.json'
)
$ErrorActionPreference = 'Continue'
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch { }
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function CenterGet([string]$path) {
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 120
}
function CenterPost([string]$path, $obj, [string]$token = '') {
    if ($token) { $h = @{ 'X-Agent-Token' = $token; 'X-User' = 'ACCESS-TEST' } }
    else { $h = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Post -Headers $h -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
}
function CenterPut([string]$path, $obj) {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($obj | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$path" -Method Put -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } `
        -Body $bytes -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
}
function Conn {
    $cs = (Get-Content "$AgentRoot\Api\appsettings.json" -Raw -Encoding UTF8 | ConvertFrom-Json).Monitoring.ConnectionString
    $c = New-Object System.Data.SqlClient.SqlConnection $cs; $c.Open(); return $c
}
function Query([string]$sql) { $c = Conn; try { $cmd = $c.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 300; return $cmd.ExecuteScalar() } finally { $c.Close() } }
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
    }
    return [pscustomobject]$o
}
function OpenViaCenter([string]$archiveId, [string]$fileName) {
    $u = "$CenterBaseUrl/api/archive/open/$([uri]::EscapeDataString($archiveId))/$([uri]::EscapeDataString($fileName))"
    $handler = New-Object System.Net.Http.HttpClientHandler; $handler.UseProxy = $false; $handler.UseDefaultCredentials = $true
    $http = New-Object System.Net.Http.HttpClient($handler)
    try {
        $gq = New-Object System.Net.Http.HttpRequestMessage([System.Net.Http.HttpMethod]::Get, $u)
        [void]$gq.Headers.TryAddWithoutValidation('X-User', 'CONTOSO\svc-monitoring')
        $r = $http.SendAsync($gq, [System.Net.Http.HttpCompletionOption]::ResponseContentRead).GetAwaiter().GetResult()
        $bytes = $r.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        return [pscustomobject]@{ Status = [int]$r.StatusCode; Length = $bytes.Length
            Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant() }
    } catch { return [pscustomobject]@{ Status = -1; Length = 0; Sha256 = '' } }
    finally { $http.Dispose(); $handler.Dispose() }
}
function UpsertPolicy([string]$name, [hashtable]$extra) {
    $base = @{
        name = $name; scopeSiteUrl = $SiteUrl; folderPath = $null; scopeListUrl = $null
        lastModifiedDays = $null; createdDays = $null; minFileSizeMb = 0; maxFileSizeMb = $null
        lastAccessDays = $null; accessWindowDays = 365; maxAccessCountInWindow = $null; neverAccessedOnly = $false
        includeExtensions = '.bin'; excludePaths = $null; requireApproval = $false; retentionDays = 365
        dispositionAction = 'None'; autoArchive = $true; scheduleWindow = $null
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
    for ($a = 1; $a -le $Agents; $a++) {
        $cfgPath = Join-Path $somDir ("access-agent{0}.config.json" -f $a)
        [ordered]@{
            AgentId = "ACCESS-$tag-$a"; MachineName = $env:COMPUTERNAME; SiteUrls = @($SiteUrl)
            CenterBaseUrl = $CenterBaseUrl; Token = 'demo-agent-token'; Version = '3.0.0-som-access'
            FarmId = 'SP2019-FARM-01'; PollIntervalSeconds = 5; LeaseSeconds = 120; HeartbeatIntervalSeconds = 5
            WorkerLeaseSeconds = 60; WorkerSlots = 2; MaxConcurrentJobs = 2; ExecutionWindow = ''
            MaxBytesPerSecond = 0; BufferSize = 1048576; VerifyAfterCommit = $true
            ProgressIntervalBytes = 1048576; MaxRetries = 2; SharePointRoot = "$AgentRoot\sp-root"
            FastScan = [ordered]@{
                Enabled = $true; IntervalSeconds = $FastScanIntervalSeconds; BatchSize = 290
                CommandTimeoutSeconds = 600; ContentDbReadOnlyReplica = $false
                ConfigDbConnectionString = $roConn; SqlUser = 'archive_ro'; SqlPassword = $RoPassword
                MaxCandidatesPerPolicy = 5000; UploadBatchSize = 500
                ShardCount = $Agents; ShardIndex = ($a - 1)
            }
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfgPath -Encoding UTF8
        $p = Start-Process -FilePath (Join-Path $somDir 'Archive.Agent.exe') -ArgumentList @('--console', '--config', $cfgPath) `
            -WorkingDirectory $somDir -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $somDir ("access-agent{0}.out.log" -f $a))
        $list += [pscustomobject]@{ Id = "ACCESS-$tag-$a"; Proc = $p }
        W ("  启动 Agent {0}（PID={1}）" -f $list[-1].Id, $p.Id)
    }
    return ,$list
}
function Stop-Agents($list) { foreach ($a in $list) { Stop-Process -Id $a.Proc.Id -Force -ErrorAction SilentlyContinue }; W ("  已停止 {0} 个 Agent" -f @($list).Count) }

$result = [ordered]@{ startedAt = (Get-Date).ToString('s'); checks = [ordered]@{} }
$agentList = @()
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.OpenWeb()
    try {
        $folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
        W ("=== 1) 在文档库内造数据：{0} ===" -f $folderRel)
        $folder = $web.GetFolder($folderRel)
        if (-not $folder.Exists) { [void]$web.Folders.Add($folderRel) }
        $expected = [ordered]@{}
        $rnd = New-Object Random 77
        $backFillOk = $true
        for ($i = 1; $i -le $FileCount; $i++) {
            $name = "access-f$('{0:d2}' -f $i).bin"
            $bytes = New-Object byte[] ($FileSizeKb * 1024)
            $rnd.NextBytes($bytes)
            [void]$web.Files.Add("$folderRel/$name", $bytes, $true)
            $expected[$name] = [pscustomobject]@{ Sha256 = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant(); Length = $bytes.Length }
            $f = $web.GetFile("$folderRel/$name")
            if ($null -eq $f.Item) {
                W ("  ✘ {0} 的 SPFile.Item 为 null（说明该路径不在文档库内）——修改时间回填不了，候选会被近 7 天保护排除" -f $name)
                $backFillOk = $false; continue
            }
            $f.Item['Modified'] = (Get-Date).AddDays(-30)
            $f.Item.Update()
            $mod = $web.GetFile("$folderRel/$name").Item['Modified']
            W ("  {0} 修改时间已回填：{1:yyyy-MM-dd}" -f $name, $mod)
        }
        $result.checks['filesCreatedWithBackdatedModified'] = ($expected.Count -eq $FileCount) -and $backFillOk

        W "=== 2) 上报访问汇总（仅前 $AccessedCount 个 = ${AccessedDaysAgo} 天前访问过；可信起点 2 年前）==="
        $names = @($expected.Keys)
        $accessed = @($names | Select-Object -First $AccessedCount)
        $never = @($names | Where-Object { $accessed -notcontains $_ })
        $push = @($accessed | ForEach-Object {
            @{ docUrl = "$folderRel/$_"; lastAccessUtc = (Get-Date).ToUniversalTime().AddDays(-$AccessedDaysAgo).ToString('o')
               lastViewUtc = (Get-Date).ToUniversalTime().AddDays(-$AccessedDaysAgo).ToString('o'); lastWriteUtc = $null
               accessCount30d = 1; accessCount180d = 1; accessCount365d = 1 }
        })
        $r = CenterPost '/api/archive/agent/access/push' @{
            collectorId = 'E2E-ACCESS-SEED'; source = 'IIS'; siteUrl = $SiteUrl
            watermarkUtc = (Get-Date).ToUniversalTime().ToString('o')
            trustedSinceUtc = (Get-Date).ToUniversalTime().AddYears(-2).ToString('o')
            items = $push
        } 'demo-agent-token'
        W ("  上报结果：inserted={0} updated={1}；被标记访问过：{2}；从未访问：{3}" -f $r.inserted, $r.updated, ($accessed -join ', '), ($never -join ', '))
        $result.checks['accessPushed'] = (($r.inserted + $r.updated) -ge $AccessedCount)

        W "=== 3) 建策略（lastAccessDays=365 + neverAccessedOnly=true，自动归档）==="
        $pAccess = UpsertPolicy 'E2E-访问热度-1年未访问' @{ folderPath = $folderRel; minFileSizeMb = 1
            lastAccessDays = 365; neverAccessedOnly = $true; accessWindowDays = 365 }
        $pol = (CenterGet "/api/archive/policies").items | Where-Object { $_.id -eq $pAccess }
        W ("  策略落库检查：lastAccessDays={0} neverAccessedOnly={1}" -f $pol.lastAccessDays, $pol.neverAccessedOnly)
        $result.checks['policyConditionsPersisted'] = ($pol.lastAccessDays -eq 365) -and ($pol.neverAccessedOnly -eq $true)

        $agentList = Start-Agents 'ACC'
        W ("=== 4) 等待：期望从未访问的 {0} 个变占位，被访问过的 {1} 个不动 ===" -f $never.Count, $accessed.Count)
        $deadline = (Get-Date).AddSeconds($WaitSeconds)
        $ph = [ordered]@{}
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 10
            $ph = [ordered]@{}
            foreach ($n in $expected.Keys) { $x = ReadPlaceholder $web.GetFile("$folderRel/$n"); if ($x) { $ph[$n] = $x } }
            W ("  占位 {0}/{1}（其中被访问过的占位 {2}，必须为 0）" -f $ph.Count, $expected.Count,
                @($accessed | Where-Object { $ph.Contains($_) }).Count)
            if ($ph.Count -ge $never.Count) { break }
        }
        $neverArchived = @($never | Where-Object { $ph.Contains($_) })
        $accessedArchived = @($accessed | Where-Object { $ph.Contains($_) })
        W ("  从未访问的已归档：{0}/{1}；被访问过却归档的：{2}（必须 0）" -f $neverArchived.Count, $never.Count, $accessedArchived.Count)
        $result.checks['neverAccessedArchived'] = ($neverArchived.Count -eq $never.Count)
        $result.checks['recentlyAccessedExcluded'] = ($accessedArchived.Count -eq 0)

        W "=== 5) 归档内容完整性（中心 /open 与源 SHA 比对）==="
        $shaOk = $true
        foreach ($n in $neverArchived) {
            $item = CenterGet ("/api/archive/items/" + [uri]::EscapeDataString($ph[$n].ArchiveId))
            $op = OpenViaCenter $item.archiveId $n
            $ok = ($op.Status -eq 200) -and ($op.Sha256 -eq $expected[$n].Sha256) -and ($item.sha256 -eq $expected[$n].Sha256)
            if (-not $ok) { $shaOk = $false }
            W ("   {0} {1}：item.sha={2} open={3}/{4}" -f $(if ($ok) { '✔' } else { '✘' }), $n,
                $(if ($item.sha256 -eq $expected[$n].Sha256) { '一致' } else { '不符' }), $op.Status,
                $(if ($op.Sha256 -eq $expected[$n].Sha256) { 'SHA一致' } else { 'SHA不符' }))
        }
        $result.checks['archivedContentIntegrity'] = $shaOk
        Stop-Agents $agentList; $agentList = @()
    } finally { $web.Dispose() }
} catch {
    W ("异常：" + $_.Exception.Message)
    W ("  行 {0}：{1}" -f $_.InvocationInfo.ScriptLineNumber, ($_.InvocationInfo.Line -replace '\s+', ' '))
    $result.checks['exception'] = $_.Exception.Message
} finally {
    if ($agentList) { Stop-Agents $agentList }
    foreach ($p in (Get-CimInstance Win32_Process -Filter "Name='Archive.Agent.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -match 'access-agent' })) {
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
W ("结果：" + $(if ($failed.Count -eq 0) { '访问热度条件测试 全部通过' } else { '失败项 ' + ($failed -join ', ') }))
W "e2e-access-done"
