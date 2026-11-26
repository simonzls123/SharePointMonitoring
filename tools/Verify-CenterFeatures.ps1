<#
.SYNOPSIS
管理中心"生产级"功能自检（PRD v3 R1/R3/R10 对应接口），可重复 N 轮。

.DESCRIPTION
对本机或远端中心逐轮探测：健康、策略统计（R1-2）、访问采集健康度（R3）、打开观测统计（R10-4）、
归档告警规则与活动告警（R10-5）、Agent 监控（R6/R10-1）。任一轮任一项失败即退出码 1。

.EXAMPLE
.\tools\Verify-CenterFeatures.ps1 -BaseUrl http://192.0.2.3:5000 -Rounds 3 -OutFile verify-center.json
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = 'http://192.0.2.3:5000',
    [int]$Rounds = 3,
    [string]$User = 'CONTOSO\svc-monitoring',
    [string]$OutFile = ''
)

$ErrorActionPreference = 'Stop'
$headers = @{ 'X-User' = $User; 'X-Role' = 'SystemAdmin' }
$archiveRules = @('ARCHIVE_AGENT_OFFLINE', 'ARCHIVE_SCAN_STALLED', 'ARCHIVE_REVIEW_REJECT_RATE',
    'ARCHIVE_JOB_FAIL_RATE', 'ARCHIVE_STORAGE_UNAVAILABLE', 'ARCHIVE_OPEN_ERROR_RATE')

function Get-Json([string]$path) {
    $r = Invoke-WebRequest -Uri "$BaseUrl$path" -Headers $headers -UseBasicParsing -TimeoutSec 30 -SkipHttpErrorCheck
    $text = if ($r.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($r.Content) } else { [string]$r.Content }
    return [pscustomobject]@{ Status = [int]$r.StatusCode; Text = $text }
}

$report = @()
for ($round = 1; $round -le $Rounds; $round++) {
    $checks = [ordered]@{}
    $detail = [ordered]@{}

    $h = Get-Json '/health'
    $checks['health'] = ($h.Status -eq 200)
    $detail['health'] = $h.Text.Trim()

    $p = Get-Json '/api/archive/policies'
    $ok = $false; $pInfo = "status=$($p.Status)"
    if ($p.Status -eq 200) {
        $j = $p.Text | ConvertFrom-Json
        $hasStats = @($j.PSObject.Properties.Name) -contains 'stats'
        $statsCount = if ($hasStats) { @($j.stats).Count } else { 0 }
        $ok = $hasStats -and ($statsCount -eq @($j.items).Count)
        $pInfo += " policies=$(@($j.items).Count) stats=$(if ($hasStats) { $statsCount } else { '缺失' })"
    }
    $checks['policies+stats'] = $ok
    $detail['policies+stats'] = $pInfo

    $o = Get-Json '/api/archive/open-audit/stats?windowHours=24&top=10'
    $ok = $false; $oInfo = "status=$($o.Status)"
    if ($o.Status -eq 200) {
        $j = $o.Text | ConvertFrom-Json
        $ok = ($null -ne $j.allowed) -and ($null -ne $j.writeAttempts) -and ($null -ne $j.topDocs)
        $oInfo += " window=$($j.windowHours)h allowed=$($j.allowed) deniedNoPerm=$($j.deniedNoPermission) anonymous=$($j.deniedAnonymous) writeBlocked=$($j.writeAttempts) notFound=$($j.notFound) errors=$($j.errors) docs=$(@($j.topDocs).Count)"
    }
    $checks['open-audit-stats'] = $ok
    $detail['open-audit-stats'] = $oInfo

    $c = Get-Json '/api/archive/access/collector-health'
    $ok = $false; $cInfo = "status=$($c.Status)"
    if ($c.Status -eq 200) {
        $j = $c.Text | ConvertFrom-Json
        $cols = @($j.collectors)
        $ok = $cols.Count -ge 1
        $cInfo += " collectors=$($cols.Count) healthy=$(@($cols | Where-Object { $_.healthy }).Count)"
    }
    $checks['collector-health'] = $ok
    $detail['collector-health'] = $cInfo

    $r = Get-Json '/api/rules'
    $ok = $false; $rInfo = "status=$($r.Status)"
    if ($r.Status -eq 200) {
        $j = $r.Text | ConvertFrom-Json
        $codes = @($j.items | ForEach-Object { $_.ruleCode }) + @($j | ForEach-Object { $_.ruleCode })
        $have = @($archiveRules | Where-Object { $codes -contains $_ })
        $ok = $have.Count -eq $archiveRules.Count
        $rInfo += " archiveRules=$($have.Count)/$($archiveRules.Count)"
    }
    $checks['archive-alert-rules'] = $ok
    $detail['archive-alert-rules'] = $rInfo

    $a = Get-Json '/api/alerts?objectType=Archive&pageSize=50'
    $aInfo = "status=$($a.Status)"
    if ($a.Status -eq 200) {
        $j = $a.Text | ConvertFrom-Json
        $aInfo += " archiveAlerts=$(@($j.items).Count)"
        $checks['archive-alerts-query'] = $true
    } else { $checks['archive-alerts-query'] = $false }
    $detail['archive-alerts-query'] = $aInfo

    $m = Get-Json '/api/archive/agents/monitor'
    $ok = $false; $mInfo = "status=$($m.Status)"
    if ($m.Status -eq 200) {
        $j = $m.Text | ConvertFrom-Json
        $agents = @($j.agents)
        $ok = $true
        $mInfo += " agents=$($agents.Count) sites=$(@($agents | ForEach-Object { $_.sites }).Count)"
    }
    $checks['agent-monitor'] = $ok
    $detail['agent-monitor'] = $mInfo

    $failed = @($checks.Keys | Where-Object { -not $checks[$_] })
    if ($env:VERIFY_DEBUG) { Write-Host ("DEBUG detail=" + ($detail | ConvertTo-Json -Compress)) }
    Write-Host ("==== 第 {0}/{1} 轮 ====" -f $round, $Rounds)
    foreach ($k in $checks.Keys) {
        Write-Host ("  [{0}] {1} — {2}" -f $(if ($checks[$k]) { 'PASS' } else { 'FAIL' }), $k, $detail[$k])
    }
    $report += [pscustomobject]@{ round = $round; failed = $failed.Count; checks = $checks; detail = $detail }
    if ($failed.Count -gt 0) { $script:anyFailed = $true }
}

if ($OutFile) { $report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $OutFile -Encoding UTF8 }
if ($script:anyFailed) { Write-Host "结果：存在失败项"; exit 1 }
Write-Host ("结果：{0} 轮全部通过" -f $Rounds)
