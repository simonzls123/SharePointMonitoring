<#
.SYNOPSIS
PRD v3 A22 演练（第一半）：策略停用后 Agent 不再收到、手动扫描被拒绝，且 SharePoint 站点不受影响。

.DESCRIPTION
从任意机器通过 HTTP 执行：
  1) 新建一条"停用"策略（enabled=false）；
  2) 校验该策略不在 Agent 策略下发列表里；
  3) 手动扫描该策略 → 期望 409 PolicyDisabled；
  4) 校验 SP 站点仍可访问（HTTP 200）；
  5) 打印该策略在列表里的 enabled 与统计。
配合 tools/Deploy-Center.ps1 -Action rollback|deploy 可验证"回退旧版中心后守卫消失、再前滚恢复"。
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = 'http://192.0.2.3:5000',
    [string]$SiteUrl = 'http://win-0hcos5to4j1/sites/ArchTest01',
    [string]$SpProbeUrl = 'http://192.0.2.3/sites/ArchTest01',
    [string]$SpUser = 'CONTOSO\svc-monitoring',
    [string]$SpPassword = $env:ARCHIVE_REMOTE_PASSWORD,
    [string]$AgentToken = 'demo-agent-token',
    [bool]$ExpectScanRejected = $true,
    [string]$OutFile = ''
)

$ErrorActionPreference = 'Stop'
$admin = @{ 'X-User' = 'CONTOSO\svc-monitoring'; 'X-Role' = 'SystemAdmin' }
$agent = @{ 'X-User' = 'WIN-APP02'; 'X-Agent-Token' = $AgentToken }
$results = [ordered]@{}
function Call([string]$method, [string]$path, $headers, $body) {
    $args = @{ Uri = "$BaseUrl$path"; Method = $method; Headers = $headers; UseBasicParsing = $true; TimeoutSec = 60; SkipHttpErrorCheck = $true }
    if ($body) { $args['Body'] = ($body | ConvertTo-Json -Depth 6); $args['ContentType'] = 'application/json' }
    $r = Invoke-WebRequest @args
    $t = if ($r.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($r.Content) } else { [string]$r.Content }
    return [pscustomobject]@{ Status = [int]$r.StatusCode; Text = $t }
}

$name = "A22-回滚演练-停用策略"
$policy = @{
    name = $name; scopeSiteUrl = $SiteUrl; folderPath = $null; scopeListUrl = $null
    lastModifiedDays = 180; createdDays = $null; minFileSizeMb = 0; maxFileSizeMb = $null
    lastAccessDays = $null; accessWindowDays = 365; maxAccessCountInWindow = $null; neverAccessedOnly = $false
    includeExtensions = '.bin'; excludePaths = $null; requireApproval = $true; retentionDays = 365
    dispositionAction = 'None'; autoArchive = $false; scheduleWindow = $null
    placeholderMode = 'ReadOnlyProxy'; onlineOpenEnabled = $true; enabled = $false
}
# 复用已存在的演练策略（避免每次演练都新增一条）；没有才新建
$all = (Call 'GET' '/api/archive/policies' $admin $null).Text | ConvertFrom-Json
$existing = @($all.items | Where-Object { $_.name -like "$name*" }) | Select-Object -First 1
if ($existing) {
    $policyId = $existing.id
    $policy.name = "$name-" + (Get-Date -Format 'HHmmss')
    $put = Call 'PUT' "/api/archive/policies/$policyId" $admin $policy
    if ($put.Status -ne 200) { throw "更新演练策略失败：$($put.Status) $($put.Text)" }
    Write-Host ("1) 复用演练策略 id={0}，已重置为停用状态" -f $policyId)
} else {
    $policy.name = "$name-" + (Get-Date -Format 'HHmmss')
    $create = Call 'POST' '/api/archive/policies' $admin $policy
    if ($create.Status -ne 200) { throw "建策略失败：$($create.Status) $($create.Text)" }
    $created = $create.Text | ConvertFrom-Json
    $policyId = $created.id
    Write-Host ("1) 已新建停用策略 id={0} enabled={1}" -f $policyId, $created.enabled)
}
$rowCheck = @(((Call 'GET' '/api/archive/policies' $admin $null).Text | ConvertFrom-Json).items | Where-Object { $_.id -eq $policyId }) | Select-Object -First 1
$results['createDisabledPolicy'] = ($rowCheck.enabled -eq $false)

$feed = Call 'GET' ("/api/archive/agent/policies?siteUrl=" + [uri]::EscapeDataString($SiteUrl)) $agent $null
$feedIds = @(($feed.Text | ConvertFrom-Json).policies | ForEach-Object { $_.policyId })
$notDelivered = -not ($feedIds -contains $policyId)
Write-Host ("2) Agent 下发列表包含该停用策略？{0}（列表 {1} 条）" -f (-not $notDelivered), $feedIds.Count)
$results['disabledPolicyNotDelivered'] = $notDelivered

$scan = Call 'POST' "/api/archive/policies/$policyId/scan" $admin $null
$rejected = ($scan.Status -eq 409 -and $scan.Text -match 'PolicyDisabled')
Write-Host ("3) 手动扫描停用策略 => HTTP {0} {1}" -f $scan.Status, $scan.Text.Trim())
$results['scanRejectedWhenDisabled'] = ($rejected -eq $ExpectScanRejected)

$spArgs = @{ Uri = $SpProbeUrl; UseBasicParsing = $true; TimeoutSec = 60; SkipHttpErrorCheck = $true }
if ($SpPassword) {
    $spArgs['Credential'] = New-Object System.Management.Automation.PSCredential($SpUser, (ConvertTo-SecureString $SpPassword -AsPlainText -Force))
    $spArgs['AllowUnencryptedAuthentication'] = $true
}
$sp = Invoke-WebRequest @spArgs
Write-Host ("4) SharePoint 站点 {0} => HTTP {1}（归档/停用不影响 SP 使用）" -f $SpProbeUrl, $sp.StatusCode)
$results['spUnaffected'] = ($sp.StatusCode -eq 200)

$list = (Call 'GET' '/api/archive/policies' $admin $null).Text | ConvertFrom-Json
$row = @($list.items | Where-Object { $_.id -eq $policyId }) | Select-Object -First 1
$stat = @($list.stats | Where-Object { $_.policyId -eq $policyId }) | Select-Object -First 1
Write-Host ("5) 列表回读：enabled={0} 命中={1} 已归档={2} 失败={3} 扫描状态={4}" -f $row.enabled, $stat.scanHitCount, $stat.archivedCount, $stat.failedCount, $stat.scanStatus)
$results['policyVisibleAsDisabled'] = ($row.enabled -eq $false)

if ($OutFile) { $results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $OutFile -Encoding UTF8 }
$failed = @($results.Keys | Where-Object { -not $results[$_] })
if ($failed.Count -gt 0) { Write-Host ("结果：失败项 {0}" -f ($failed -join ', ')); exit 1 }
Write-Host ("结果：全部符合预期（策略 id={0} 保留为演练留痕，停用状态）" -f $policyId)
