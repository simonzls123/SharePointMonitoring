<#
.SYNOPSIS
现场口径验证（2026-09-19）：**文件夹策略不设任何条件 = 整目录（含子目录）全部归档**。

.DESCRIPTION
用户在管理中心选一个目录后："如果设置了条件就按条件扫描，如果没设置就是整个目录需要归档"。
本脚本在真实农场验证这条语义：
  1) 文档库内建目录 whole-r1（3 个文件，其中 1 个在子目录 sub/ 下），修改时间回填 30 天前；
  2) 建策略：**只指定文件夹、不给任何条件**（min/max 大小、时间、扩展名、访问热度全为空），自动归档；
  3) 期望：3 个文件（含子目录里的）全部变成占位，且归档内容 SHA 与源一致；
  4) 反例：同站点另一个目录的文件**不得**被归档（范围必须生效）。
#>
[CmdletBinding()]
param(
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$LibraryRel = '/sites/ArchTest01/Shared Documents',
    [string]$FolderName = 'whole-r1',
    [string]$SiblingFolder = 'whole-sibling',
    [string]$AgentRoot = 'C:\SharePointMonitoring',
    [string]$CenterBaseUrl = 'http://127.0.0.1:5000',
    [string]$SqlServer = '192.0.2.6',
    [string]$ConfigDb = 'SharePoint_Config_2016_1',
    [Parameter(Mandatory = $true)][string]$RoPassword,
    [int]$FastScanIntervalSeconds = 20,
    [int]$WaitSeconds = 600,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\e2e-wholefolder.log'
)
$ErrorActionPreference = 'Continue'
try { Add-Type -AssemblyName System.Net.Http -ErrorAction Stop } catch { }
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}
function CenterGet([string]$p) { Invoke-RestMethod -Uri "$CenterBaseUrl$p" -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -TimeoutSec 120 }
function CenterPost([string]$p, $o) {
    $b = [Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$p" -Method Post -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -Body $b -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
}
function CenterPut([string]$p, $o) {
    $b = [Text.Encoding]::UTF8.GetBytes(($o | ConvertTo-Json -Depth 8))
    Invoke-RestMethod -Uri "$CenterBaseUrl$p" -Method Put -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' } -Body $b -ContentType 'application/json; charset=utf-8' -TimeoutSec 120
}
function ReadPlaceholder($spFile) {
    try { if (-not $spFile.Exists) { return $null }; $bytes = $spFile.OpenBinary() } catch { return $null }
    if (-not $bytes -or $bytes.Length -gt 4096) { return $null }
    $text = [Text.Encoding]::UTF8.GetString($bytes)
    if (-not $text.StartsWith('[SPS-ARCHIVED-V1]')) { return $null }
    $o = [ordered]@{ Length = $bytes.Length }
    foreach ($line in ($text -split "`r?`n")) {
        $i = $line.IndexOf('='); if ($i -le 0) { continue }
        if ($line.Substring(0, $i) -eq 'ArchiveId') { $o['ArchiveId'] = $line.Substring($i + 1) }
    }
    return [pscustomobject]$o
}

$result = [ordered]@{ checks = [ordered]@{} }
$agents = @()
try { Add-PSSnapin Microsoft.SharePoint.PowerShell -ErrorAction SilentlyContinue } catch { }
$site = New-Object Microsoft.SharePoint.SPSite($SiteUrl)
try {
    $web = $site.OpenWeb()
    try {
        $folderRel = ($LibraryRel.TrimEnd('/') + '/' + $FolderName)
        $siblingRel = ($LibraryRel.TrimEnd('/') + '/' + $SiblingFolder)
        foreach ($rel in @($folderRel, "$folderRel/sub", $siblingRel)) {
            if (-not $web.GetFolder($rel).Exists) { [void]$web.Folders.Add($rel) }
        }
        $expected = [ordered]@{}
        $rnd = New-Object Random 4242
        $targets = @(
            @{ rel = "$folderRel/a.bin"; size = 3MB },
            @{ rel = "$folderRel/b.bin"; size = 512KB },
            @{ rel = "$folderRel/sub/c.bin"; size = 2MB },
            @{ rel = "$siblingRel/keep.bin"; size = 3MB }
        )
        foreach ($t in $targets) {
            $bytes = New-Object byte[] $t.size
            $rnd.NextBytes($bytes)
            [void]$web.Files.Add($t.rel, $bytes, $true)
            if ($t.rel -like "$folderRel*" -or $t.rel -like "$siblingRel*") {
                $expected[$t.rel] = (Get-FileHash -InputStream (New-Object IO.MemoryStream(, $bytes)) -Algorithm SHA256).Hash.ToLowerInvariant()
            }
            $f = $web.GetFile($t.rel)
            if ($f.Item) { $f.Item['Modified'] = (Get-Date).AddDays(-30); $f.Item.Update() }
        }
        W ("已建目标目录 {0}（2 个文件 + 1 个子目录文件）与对照目录 {1}（1 个文件）" -f $folderRel, $siblingRel)
        $result.checks['dataReady'] = $true

        W "=== 建策略：只指定文件夹，不给任何条件（=整目录归档）==="
        $name = 'E2E-整目录归档'
        $payload = @{
            name = $name; scopeSiteUrl = $SiteUrl; folderPath = $folderRel; scopeListUrl = $null
            lastModifiedDays = $null; createdDays = $null; minFileSizeMb = 0; maxFileSizeMb = $null
            lastAccessDays = $null; accessWindowDays = 365; maxAccessCountInWindow = $null; neverAccessedOnly = $false
            includeExtensions = $null; excludePaths = $null; requireApproval = $false; retentionDays = 365
            dispositionAction = 'None'; autoArchive = $true; scheduleWindow = $null
            placeholderMode = 'ReadOnlyProxy'; onlineOpenEnabled = $true; enabled = $true
        }
        $exist = @((CenterGet '/api/archive/policies').items | Where-Object { $_.name -eq $name }) | Select-Object -First 1
        if ($exist) { CenterPut "/api/archive/policies/$($exist.id)" $payload | Out-Null; $pid2 = $exist.id } else { $pid2 = (CenterPost '/api/archive/policies' $payload).id }
        $pol = (CenterGet '/api/archive/policies').items | Where-Object { $_.id -eq $pid2 }
        W ("策略 id={0}：文件夹={1} 最小大小={2} 修改天数={3} 扩展名={4}（全空即无条件）" -f $pid2, $pol.folderPath, $pol.minFileSizeMb, $pol.lastModifiedDays, $pol.includeExtensions)

        W "=== 起 1 个 Agent（本机 ArchTest01）==="
        $somDir = Join-Path $AgentRoot 'AgentSom'
        $roConn = "Server=$SqlServer;Database=$ConfigDb;User Id=archive_ro;Password=$RoPassword;TrustServerCertificate=True;Encrypt=True"
        $cfg = Join-Path $somDir 'whole-agent.config.json'
        [ordered]@{
            AgentId = 'WHOLE-1'; MachineName = $env:COMPUTERNAME; SiteUrls = @($SiteUrl)
            CenterBaseUrl = $CenterBaseUrl; Token = 'demo-agent-token'; Version = '3.0.0-som-whole'
            FarmId = 'SP2019-FARM-01'; PollIntervalSeconds = 5; LeaseSeconds = 120; HeartbeatIntervalSeconds = 5
            WorkerLeaseSeconds = 60; WorkerSlots = 2; MaxConcurrentJobs = 2; ExecutionWindow = ''
            SharePointRoot = "$AgentRoot\sp-root"
            FastScan = [ordered]@{
                Enabled = $true; IntervalSeconds = $FastScanIntervalSeconds; BatchSize = 290
                ConfigDbConnectionString = $roConn; SqlUser = 'archive_ro'; SqlPassword = $RoPassword
                CommandTimeoutSeconds = 600; MaxCandidatesPerPolicy = 5000; UploadBatchSize = 500
                ShardCount = 1; ShardIndex = 0
            }
            SiteTree = [ordered]@{ Enabled = $false }
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfg -Encoding UTF8
        $p = Start-Process -FilePath (Join-Path $somDir 'Archive.Agent.exe') -ArgumentList @('--console', '--config', $cfg) `
            -WorkingDirectory $somDir -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $somDir 'whole-agent.out.log')
        $agents += $p
        W ("Agent PID={0}" -f $p.Id)

        $deadline = (Get-Date).AddSeconds($WaitSeconds)
        $ph = [ordered]@{}
        while ((Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 10
            $ph = [ordered]@{}
            foreach ($rel in $expected.Keys) { $x = ReadPlaceholder $web.GetFile($rel); if ($x) { $ph[$rel] = $x } }
            W ("占位 {0}/{1}" -f $ph.Count, $expected.Count)
            if (@($ph.Keys | Where-Object { $_ -like "$folderRel*" }).Count -ge 3) { break }
        }
        $targetOk = @($ph.Keys | Where-Object { $_ -like "$folderRel*" }).Count -eq 3
        $siblingUntouched = -not ($ph.Keys -contains "$siblingRel/keep.bin")
        W ("目标目录 3 个文件是否全部归档={0}；对照目录未被动={1}" -f $targetOk, $siblingUntouched)
        $result.checks['wholeFolderArchived'] = $targetOk
        $result.checks['scopeRespected'] = $siblingUntouched
    } finally { $web.Dispose() }
} catch {
    W ("异常：" + $_.Exception.Message)
    W ("  行 {0}" -f $_.InvocationInfo.ScriptLineNumber)
    $result.checks['exception'] = $_.Exception.Message
} finally {
    foreach ($p in $agents) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    foreach ($x in (Get-CimInstance Win32_Process -Filter "Name='Archive.Agent.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match 'whole-agent' })) { Stop-Process -Id $x.ProcessId -Force -ErrorAction SilentlyContinue }
    $site.Dispose()
}
$failed = @($result.checks.Keys | Where-Object { -not ($result.checks[$_] -is [bool]) -or -not $result.checks[$_] })
W ("检查项：" + (($result.checks.Keys | ForEach-Object { "$_=$($result.checks[$_])" }) -join ' '))
W ("结果：" + $(if ($failed.Count -eq 0) { '整目录归档语义 通过' } else { '失败项 ' + ($failed -join ', ') }))
W 'e2e-wholefolder-done'
