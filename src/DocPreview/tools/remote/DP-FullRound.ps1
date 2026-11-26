<#
.SYNOPSIS
真实一轮（按用户要求）：放 docx → 建/更新规则 → **用 SOM Agent 真归档** → 验证三处打开方式。

.DESCRIPTION
  1) SOM 把 docx 放进 /sites/ArchTest01/Shared Documents/dp-demo（修改时间回填 30 天，避开"近期修改保护"）
  2) 中心建/复用策略：范围=该文件夹、includeExtensions=.docx、免审批 + 自动归档 + ReadOnlyProxy 占位 + 在线打开
  3) 启动 1 个 SOM 版 Agent（FastScan 30s，走只读账号 archive_ro）→ 它扫描/复核/入队/归档（读源→存 blob→写占位→删源）
  4) 用 **SP 真实状态**判定：原位置变成占位（能解析出 ArchiveId / Sha256）
  5) 三处验证：
     A. SP：占位内容（含 ArchiveId/Sha256）
     B. 管理中心：archive_item=Archived、blob SHA 一致、中心只读打开返回真实 docx、DocPreview 会话健康
     C. WebDAV：PROPFIND 能看到该文件；GET 能取到**真实 docx**（Office 打开就是走这条）
  6) 输出 JSON + 日志，并打印"到哪里验证"
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryUrl = '/sites/ArchTest01/Shared Documents',
    [string]$FolderName = 'dp-demo',
    [string]$FileName = '功能介绍.docx',
    [string]$SourceFile = 'C:\SharePointMonitoring\_drop\demo-samples\styled-word.docx',
    [string]$PolicyName = 'DP-打通验证-docx',
    # 归档的扩展名过滤（PDF 验证时传 '.pdf'）
    [string]$IncludeExtensions = '.docx',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$DocPreviewBase = 'http://192.0.2.3:8080',
    [string]$AgentRoot = 'C:\SharePointMonitoring',
    [string]$SqlServer = '192.0.2.6',
    [string]$ConfigDb = 'SharePoint_Config_2016_1',
    [string]$RoUser = 'archive_ro',
    [string]$RoPassword = 'REPLACE_WITH_SECRET',
    [string]$StorageRoot = 'C:\SharePointMonitoring\Archive',
    [int]$AgentCount = 1,
    [int]$FastScanIntervalSeconds = 30,
    [int]$WaitSeconds = 900,
    [switch]$KeepAgentsRunning,
    [string]$ResultPath = 'C:\SharePointMonitoring\tools\dp-round.json',
    [string]$LogFile = 'C:\SharePointMonitoring\tools\dp-round.log'
)
$ErrorActionPreference = 'Continue'
$lines = New-Object System.Collections.Generic.List[string]
function W([string]$m) { $l = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m; $lines.Add($l) | Out-Null; Write-Host $l; try { Add-Content -LiteralPath $LogFile -Value $l -Encoding UTF8 } catch { } }
function CH() { @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } }
function CenterGet([string]$p) { Invoke-RestMethod -Uri "$CenterBaseUrl$p" -Headers (CH) -TimeoutSec 90 }
function CenterPost([string]$p, $o) {
    $b = [Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$p" -Method Post -Headers (CH) -Body $b -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
}
function CenterPut([string]$p, $o) {
    $b = [Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$p" -Method Put -Headers (CH) -Body $b -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
}
function ShaOf([byte[]]$b) { (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $b)) -Algorithm SHA256).Hash.ToLowerInvariant() }

$r = [ordered]@{ startedAt = (Get-Date).ToString('s'); siteUrl = $SiteUrl; folder = "$LibraryUrl/$FolderName"; file = $FileName; checks = [ordered]@{} }
$agentList = @()
try {
    Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue
    if (-not (Test-Path $SourceFile)) { throw "找不到源 docx：$SourceFile" }
    $srcBytes = [IO.File]::ReadAllBytes($SourceFile)
    $srcSha = ShaOf $srcBytes
    W ("源文件 {0}：{1} 字节 sha256={2}" -f $FileName, $srcBytes.Length, $srcSha.Substring(0, 12))
    $r.sourceBytes = $srcBytes.Length; $r.sourceSha256 = $srcSha

    $site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
    $web = $site.OpenWeb()
    $folderRel = ($LibraryUrl.TrimEnd('/') + '/' + $FolderName)
    $fileRel = "$folderRel/$FileName"

    # ---------- 1) 放文件 ----------
    $folder = $web.GetFolder($folderRel)
    if (-not $folder.Exists) { $web.Folders.Add($folderRel) | Out-Null; W "1) 新建文件夹 $folderRel" } else { W "1) 文件夹已存在 $folderRel" }
    $existing = $web.GetFile($fileRel)
    if ($existing.Exists) { $existing.Delete(); W "   已删除同名旧文件（重置场景）" }
    $web.Files.Add($fileRel, $srcBytes, $true) | Out-Null
    $f = $web.GetFile($fileRel)
    # 生产级测试归档的是冷数据：把修改时间回填 30 天，避开 Agent 的"近期修改保护"
    $f.Item['Modified'] = (Get-Date).AddDays(-30); $f.Item.Update()
    W ("   已放入 {0}（{1} 字节，修改时间回填 30 天）" -f $fileRel, $srcBytes.Length)
    $r.checks['filePlaced'] = $web.GetFile($fileRel).Exists

    # ---------- 2) 规则 ----------
    $policy = @( (CenterGet '/api/archive/policies').items | Where-Object { $_.name -eq $PolicyName } ) | Select-Object -First 1
    $payload = @{
        name = $PolicyName; scopeSiteUrl = $SiteUrl; folderPath = $folderRel; scopeListUrl = $null
        lastModifiedDays = $null; createdDays = $null; minFileSizeMb = 0; maxFileSizeMb = $null
        lastAccessDays = $null; accessWindowDays = 365; maxAccessCountInWindow = $null; neverAccessedOnly = $false
        includeExtensions = $IncludeExtensions; excludePaths = $null; requireApproval = $false; retentionDays = 365
        dispositionAction = 'None'; autoArchive = $true; scheduleWindow = $null
        placeholderMode = 'ReadOnlyProxy'; onlineOpenEnabled = $true; enabled = $true
    }
    if ($policy) { CenterPut "/api/archive/policies/$($policy.id)" $payload | Out-Null; $policyId = $policy.id; W "2) 复用策略 id=$policyId（免审批 + 自动归档 + $IncludeExtensions + 在线打开）" }
    else { $created = CenterPost '/api/archive/policies' $payload; $policyId = $created.id; W "2) 新建策略 id=$policyId" }
    $r.policyId = $policyId; $r.checks['policyReady'] = [bool]$policyId

    # ---------- 3) 启动 SOM Agent ----------
    $somDir = Join-Path $AgentRoot 'AgentSom'
    if (-not (Test-Path (Join-Path $somDir 'Archive.Agent.exe'))) { throw "缺少 SOM 版 Agent：$somDir" }
    $roConn = "Server=$SqlServer;Database=$ConfigDb;User Id=$RoUser;Password=$RoPassword;TrustServerCertificate=True;Encrypt=True"
    for ($a = 1; $a -le $AgentCount; $a++) {
        $cfgPath = Join-Path $somDir ("dp-agent{0}.config.json" -f $a)
        [ordered]@{
            AgentId = "DP-AGENT-$a"; MachineName = $env:COMPUTERNAME; SiteUrls = @($SiteUrl)
            CenterBaseUrl = $CenterBaseUrl; Token = 'demo-agent-token'; Version = '3.0.0-som-dp'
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
            -WorkingDirectory $somDir -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $somDir ("dp-agent{0}.out.log" -f $a))
        $agentList += [pscustomobject]@{ Id = "DP-AGENT-$a"; Proc = $p }
        W ("3) 启动 Agent {0}（PID={1}，FastScan={2}s）" -f "DP-AGENT-$a", $p.Id, $FastScanIntervalSeconds)
    }
    $r.checks['agentStarted'] = ($agentList.Count -ge 1)

    # ---------- 4) 等原位置变成占位（SP 真实状态） ----------
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    $placeholderText = ''
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 10
        try { $placeholderText = [Text.Encoding]::UTF8.GetString($web.GetFile($fileRel).OpenBinary()) } catch { $placeholderText = '' }
        $isPh = $placeholderText -like '*SPS-ARCHIVED-V1*'
        W ("   等待归档：占位={0}" -f $isPh)
        if ($isPh) { break }
    }
    $isPlaceholder = $placeholderText -like '*SPS-ARCHIVED-V1*'
    $r.checks['sourceBecamePlaceholder'] = $isPlaceholder
    $archiveId = $null; $phSha = $null
    if ($isPlaceholder) {
        $archiveId = ([regex]::Match($placeholderText, 'ArchiveId=(.+)')).Groups[1].Value.Trim()
        $phSha = ([regex]::Match($placeholderText, 'Sha256=(.+)')).Groups[1].Value.Trim()
        $r.archiveId = $archiveId; $r.placeholderSha = $phSha; $r.placeholderText = $placeholderText
        W ("4) 已归档：archiveId={0} 占位内 sha={1}" -f $archiveId, $phSha.Substring(0, [Math]::Min(12, $phSha.Length)))
    } else { W '4) 超时：原位置没有变成占位' }

    if ($archiveId) {
        # ---------- 5) 三处验证 ----------
        W '5A) SP：占位文件'
        $phLen = $web.GetFile($fileRel).Length
        $r.placeholderLength = $phLen
        W ("   原位置现在是占位：{0} 字节（原来是 {1} 字节）" -f $phLen, $srcBytes.Length)

        W '5B) 管理中心：归档项 + blob + 只读打开 + DocPreview'
        $item = CenterGet ("/api/archive/items/" + [uri]::EscapeDataString($archiveId))
        $r.itemStatus = $item.status; $r.itemSha = $item.sha256; $r.itemLength = $item.fileLength
        W ("   archive_item：status={0} sha={1} 长度={2}" -f $item.status, $item.sha256.Substring(0, 12), $item.fileLength)
        $blob = Get-ChildItem -LiteralPath $StorageRoot -Recurse -File -Filter "$archiveId.bin" -ErrorAction SilentlyContinue | Select-Object -First 1
        $blobSha = if ($blob) { (Get-FileHash -LiteralPath $blob.FullName -Algorithm SHA256).Hash.ToLowerInvariant() } else { '' }
        $r.blobPath = if ($blob) { $blob.FullName } else { $null }; $r.blobSha = $blobSha
        W ("   blob：{0} sha={1}" -f $(if ($blob) { '存在' } else { '缺失' }), $(if ($blobSha) { $blobSha.Substring(0, 12) } else { '-' }))
        # 中心只读打开：用带票据的预览 URL（与浏览器打开页不同，后者要 Windows 身份；
        # 服务端脚本走票据这条，避免"没域令牌 → 401"的误判）
        $info = CenterGet ("/api/archive/preview/info/" + [uri]::EscapeDataString($archiveId))
        $openUrl = "$CenterBaseUrl" + $info.previewUrl
        $wr = [System.Net.HttpWebRequest]::Create($openUrl); $wr.Timeout = 60000
        try {
            $resp = $wr.GetResponse(); $ms = New-Object IO.MemoryStream; $resp.GetResponseStream().CopyTo($ms); $openBytes = $ms.ToArray()
            $openSha = ShaOf $openBytes
            $r.openStatus = [int]$resp.StatusCode; $r.openBytes = $openBytes.Length; $r.openSha = $openSha
            W ("   中心只读打开：HTTP {0} {1} 字节 sha={2}（与源一致={3}）" -f [int]$resp.StatusCode, $openBytes.Length, $openSha.Substring(0, 12), ($openSha -eq $srcSha))
        } catch { $r.openStatus = 0; W ("   中心只读打开失败：" + $_.Exception.Message) }
        try {
            $sess = CenterPost "/api/archive/$([uri]::EscapeDataString($archiveId))/docpreview?mode=view" @{}
            $r.docPreviewViewerUrl = $sess.viewerUrl
            $tk = ($sess.viewerUrl -split '/s/')[1]
            $hr = [System.Net.HttpWebRequest]::Create("$DocPreviewBase/api/sessions/$tk/content"); $hr.Method = 'HEAD'; $hr.UseDefaultCredentials = $true; $hr.Timeout = 120000
            try { $hresp = $hr.GetResponse(); $r.docPreviewHealth = $hresp.Headers['X-Preview-Health']; $r.docPreviewViewer = $hresp.Headers['X-Preview-Viewer']; W ("   DocPreview：HTTP {0} health={1} viewer={2}" -f [int]$hresp.StatusCode, $r.docPreviewHealth, $r.docPreviewViewer) }
            catch { W ("   DocPreview HEAD 失败：" + $_.Exception.Message) }
        } catch { W ("   建 DocPreview 会话失败：" + $_.Exception.Message) }

        W '5C) WebDAV：列目录 + 取文件（Office 就是走这条）'
        # 注意：$LibraryUrl 本身是 server-relative（/sites/ArchTest01/Shared Documents），
        # 而 $SiteUrl 已经包含 /sites/ArchTest01 —— 整段拼接会变成 /sites/ArchTest01/sites/ArchTest01/... → 404（实测过）。
        # 正确做法：算出库相对于站点的部分，再拼。
        $siteRel = ([uri]$SiteUrl).AbsolutePath.TrimEnd('/')
        $libRel = $LibraryUrl
        if ($libRel.StartsWith($siteRel, [StringComparison]::OrdinalIgnoreCase)) { $libRel = $libRel.Substring($siteRel.Length) }
        $davFolder = ($SiteUrl.TrimEnd('/') + $libRel.TrimEnd('/') + '/' + $FolderName).Replace(' ', '%20')
        $pf = [System.Net.HttpWebRequest]::Create($davFolder + '/'); $pf.Method = 'PROPFIND'; $pf.UseDefaultCredentials = $true
        $pf.Headers.Add('Depth', '1'); $pf.Timeout = 60000
        try {
            $presp = $pf.GetResponse(); $sr = New-Object IO.StreamReader($presp.GetResponseStream()); $xml = $sr.ReadToEnd()
            $listed = $xml -match [regex]::Escape($FileName)
            $r.webdavListed = $listed
            W ("   PROPFIND：HTTP {0}，目录里能看到 {1} = {2}" -f [int]$presp.StatusCode, $FileName, $listed)
        } catch { $r.webdavListed = $false; W ("   PROPFIND 失败：" + $_.Exception.Message) }
        $davFile = $davFolder + '/' + [uri]::EscapeDataString($FileName)
        $gf = [System.Net.HttpWebRequest]::Create($davFile); $gf.UseDefaultCredentials = $true; $gf.Timeout = 120000
        try {
            $gresp = $gf.GetResponse(); $ms2 = New-Object IO.MemoryStream; $gresp.GetResponseStream().CopyTo($ms2); $davBytes = $ms2.ToArray()
            $davSha = ShaOf $davBytes
            $r.webdavStatus = [int]$gresp.StatusCode; $r.webdavBytes = $davBytes.Length; $r.webdavSha = $davSha
            W ("   WebDAV GET：HTTP {0} {1} 字节 sha={2}（真实内容={3}）" -f [int]$gresp.StatusCode, $davBytes.Length, $davSha.Substring(0, 12), ($davSha -eq $srcSha))
        } catch { $r.webdavStatus = 0; W ("   WebDAV GET 失败：" + $_.Exception.Message) }
    }
} catch { W ("!! " + $_.Exception.Message) } finally {
    if (-not $KeepAgentsRunning) {
        foreach ($ag in $agentList) { try { Stop-Process -Id $ag.Proc.Id -Force -ErrorAction SilentlyContinue; W ("   已停止 Agent {0}" -f $ag.Id) } catch { } }
    }
    $r.finishedAt = (Get-Date).ToString('s')
    $r | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ResultPath -Encoding UTF8
    W ("结果 → " + $ResultPath)
    W 'dp-round-done'
    $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8
}
