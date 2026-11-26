<#
.SYNOPSIS
上线前"一键体检"（只读）：把发布到生产前必须确认的项逐条跑一遍并给出 PASS/FAIL。

.DESCRIPTION
覆盖（每项都对应前几轮真机验证过的能力）：
  1) 中心 API 可用（策略/看板/归档汇总）
  2) 独立预览服务 /health（转换/编辑/白名单/maxBytes）
  3) 归档 Agent 心跳（每台 < 阈值）+ 访问采集器健康度
  4) 数据新鲜度：IIS 请求汇总、访问热度、站点快照、SQL 采集
  5) 归档闭环冒烟：挑一条真实归档项 → 中心 /open 必须 200 且字节数一致
  6) 预警面：开放告警清单（区分"真实告警"与"应为 0 的陈旧节点告警"）
  7) 预览服务验收（可选，调 R-DocPreviewServiceTest.ps1）
  8) 页面回归（可选 -WithPages，调 web/scripts/prod-check-pages.mjs）

.EXAMPLE
.\R-ProductionReadiness.ps1
.\R-ProductionReadiness.ps1 -WithPages -WithPreviewTest
#>
[CmdletBinding()]
param(
    [string]$CenterBase = 'http://192.0.2.3:5000',
    [string]$PreviewBase = 'http://192.0.2.3:8080',
    [string]$ApiKey = 'REPLACE_WITH_SECRET',
    [string]$User = 'CONTOSO\svc-monitoring',
    [int]$AgentHeartbeatMaxSeconds = 300,
    [int]$DataFreshMaxMinutes = 30,
    [switch]$WithPreviewTest,
    [switch]$WithPages,
    [string]$LogPath = "$PSScriptRoot\..\runtime\r-production-readiness.log"
)
$ErrorActionPreference = 'Continue'
$results = New-Object System.Collections.Generic.List[object]
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
function Check([string]$name, [bool]$ok, [string]$detail) {
    $results.Add([pscustomobject]@{ Check = $name; Result = $(if ($ok) { 'PASS' } else { 'FAIL' }); Detail = $detail })
    W ("{0,-46} {1}  {2}" -f $name, $(if ($ok) { 'PASS' } else { 'FAIL' }), $detail)
}
try { New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null } catch { }
Set-Content -LiteralPath $LogPath -Value ("# 上线体检 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

$headers = @{ 'X-User' = $User; 'X-Role' = 'SystemAdmin' }
function Api([string]$path) { Invoke-RestMethod -Uri ($CenterBase.TrimEnd('/') + $path) -Headers $headers -TimeoutSec 90 }

W ("中心 = {0}   预览 = {1}   时间 = {2}" -f $CenterBase, $PreviewBase, (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
W ''

# ---------- 1) 中心 API ----------
try {
    $policies = Api '/api/archive/policies'
    $enabled = @($policies.items | Where-Object { $_.enabled }).Count
    Check '1. 中心 API：策略可读' ($null -ne $policies.items) ("策略总数=" + @($policies.items).Count + "，启用=" + $enabled)
    $summary = Api '/api/archive/summary'
    Check '1. 中心 API：归档汇总可读' ($null -ne $summary.archivedCount) ("已归档=" + $summary.archivedCount + " 项 / " + $summary.archivedGb + " GB")
} catch { Check '1. 中心 API' $false ('异常：' + $_.Exception.Message) }

# ---------- 2) 预览服务 ----------
try {
    $h = Invoke-RestMethod -Uri ($PreviewBase.TrimEnd('/') + '/health') -TimeoutSec 30
    Check '2. 预览服务 /health' ($h.status -eq 'ok') ("version=" + $h.version + " 转换=" + $h.conversion.enabled + " 编辑=" + $h.edit + " maxBytes=" + $h.maxBytes)
} catch { Check '2. 预览服务 /health' $false ('异常：' + $_.Exception.Message) }

# ---------- 3) Agent / 采集器 ----------
try {
    $mon = Api '/api/archive/agents/monitor'
    $bad = @($mon.agents | Where-Object { $_.heartbeatAgeSeconds -gt $AgentHeartbeatMaxSeconds })
    Check '3. 归档 Agent 心跳' ($bad.Count -eq 0) (($mon.agents | ForEach-Object { "$($_.agentId)=$($_.heartbeatAgeSeconds)s" }) -join ' ')
    $col = Api '/api/archive/access/collector-health'
    $unhealthy = @($col.collectors | Where-Object { -not $_.healthy })
    Check '3. 访问采集器健康度' ($unhealthy.Count -eq 0) ("采集器=" + @($col.collectors).Count + "，不健康=" + $unhealthy.Count)
} catch { Check '3. Agent/采集器' $false ('异常：' + $_.Exception.Message) }

# ---------- 4) 数据新鲜度 ----------
try {
    $top = Api '/api/iis/top-urls?minutes=60'
    $rows = @($top.items)
    $newest = if ($rows.Count -gt 0) { ($rows | ForEach-Object { $_.lastSeen ?? $_.bucketStart } | Sort-Object -Descending | Select-Object -First 1) } else { $null }
    Check '4. IIS 请求数据（近 1 小时）' ($rows.Count -gt 0) ("行=" + $rows.Count + " 最新=" + $newest)
    $vh = Api '/api/sp-audit/view-heat?withinMinutes=1440'
    Check '4. 访问热度数据' (($vh.totalViews -gt 0) -or ($vh.distinctDocs -gt 0)) ("views=" + $vh.totalViews + " docs=" + $vh.distinctDocs + " source=" + $vh.source)
    $sites = Api '/api/dashboard/sites?page=1&pageSize=5'
    $withStorage = @($sites.items | Where-Object { $_.storageGb -gt 0 }).Count
    Check '4. 站点容量快照' ($withStorage -gt 0) ("含容量的站点=" + $withStorage + "/" + @($sites.items).Count)
    $sql = Api '/api/sql/overview'
    Check '4. SQL 采集数据' ($null -ne $sql) ('ok')
} catch { Check '4. 数据新鲜度' $false ('异常：' + $_.Exception.Message) }

# ---------- 5) 归档闭环冒烟 ----------
try {
    $items = Api '/api/archive/items?page=1&pageSize=1&status=Archived'
    $one = @($items.items)[0]
    if (-not $one) { Check '5. 归档闭环（/open 200 + 字节一致）' $false '没有已归档项可测' }
    else {
        $url = "{0}/api/archive/open/{1}/{2}" -f $CenterBase.TrimEnd('/'), [uri]::EscapeDataString($one.archiveId), [uri]::EscapeDataString($one.fileName)
        $r = Invoke-WebRequest -Uri $url -Headers $headers -TimeoutSec 120 -UseBasicParsing
        $ok = ($r.StatusCode -eq 200) -and ($r.Content.Length -eq $one.fileLength)
        Check '5. 归档闭环（/open 200 + 字节一致）' $ok ("${($one.archiveId)} " + $r.StatusCode + " " + $r.Content.Length + " / 期望 " + $one.fileLength)
    }
} catch { Check '5. 归档闭环' $false ('异常：' + $_.Exception.Message) }

# ---------- 6) 预警面 ----------
try {
    $alerts = Api '/api/alerts?status=Open&page=1&pageSize=100'
    $open = @($alerts.items)
    $stale = @($open | Where-Object { $_.objectType -eq 'Server' -and $_.summary -match '无心跳' })
    Check '6. 开放告警：无"不存在机器"永久红警' ($stale.Count -eq 0) ("开放=" + $open.Count + "，陈旧节点告警=" + $stale.Count)
    $sla = Api '/api/alerts/stats/sla?days=7'
    # MTTA 只在"窗口内有已确认预警"时才有样本：acknowledged=0 → mtta=null 属正常（不是缺陷）；
    # 若 acknowledged>0 却算不出 MTTA，那才是真问题。
    $mttaOk = if ($sla.acknowledged -gt 0) { $null -ne $sla.mttaMinutes } else { $true }
    $note = if ($sla.acknowledged -eq 0) { '（窗口内暂无确认记录，MTTA 无样本）' } else { '' }
    Check '6. 预警 SLA 可统计' $mttaOk ("7 天：events=" + $sla.totalEvents + " ack=" + $sla.acknowledged + " MTTA=" + $sla.mttaMinutes + "min MTTR=" + $sla.mttrMinutes + "min" + $note)
} catch { Check '6. 预警面' $false ('异常：' + $_.Exception.Message) }

# ---------- 7) 预览服务验收（可选） ----------
if ($WithPreviewTest) {
    $script = Join-Path $PSScriptRoot 'R-DocPreviewServiceTest.ps1'
    if (Test-Path -LiteralPath $script) {
        W ''
        W '== 7) 预览服务验收（R-DocPreviewServiceTest.ps1）=='
        # 子脚本会 exit（失败=2），因此必须**另起进程**调用，再读它的 JSON 结果
        $resultPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\r-docpreview-service.json'
        try { if (Test-Path -LiteralPath $resultPath) { [System.IO.File]::Delete($resultPath) } } catch { }
        $psExe = (Get-Process -Id $PID).Path
        $logFile = Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\r-docpreview-service.child.log'
        & $psExe -NoProfile -ExecutionPolicy Bypass -File $script -PreviewBase $PreviewBase -CenterBase $CenterBase `
            -ApiKey $ApiKey -User $User -Parallel 6 -BigFileParallel 3 *> $logFile
        $code = $LASTEXITCODE
        $detail = '子进程退出码 ' + $code
        if (Test-Path -LiteralPath $resultPath) {
            $j = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
            $detail = "检查项=" + @($j.checks.PSObject.Properties).Count + " 通过=" + $j.passed + " 失败=" + (@($j.failed) -join ',')
            Check '7. 预览服务验收套件' ([bool]$j.passed) $detail
        } else {
            Check '7. 预览服务验收套件' $false ($detail + '（未生成结果文件，见 ' + $logFile + '）')
        }
    } else { Check '7. 预览服务验收套件' $false ('缺少 ' + $script) }
}

# ---------- 8) 页面回归（可选） ----------
if ($WithPages) {
    $webRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'web'
    $suite = Join-Path $webRoot 'scripts\prod-check-pages.mjs'
    if (Test-Path -LiteralPath $suite) {
        W ''
        W '== 8) 页面回归（prod-check-pages.mjs，约 4 分钟）=='
        Push-Location $webRoot
        try {
            $env:UI_URL = $CenterBase
            $out = & node 'scripts/prod-check-pages.mjs' 2>&1
            $last = ($out | Select-Object -Last 1)
            Check '8. 全部模块页面回归' ($out -match '未发现功能性问题') $last
        } finally { Pop-Location }
    } else { Check '8. 页面回归' $false ('缺少 ' + $suite) }
}

$failed = @($results | Where-Object { $_.Result -ne 'PASS' })
W ''
W ("体检结论：{0} 项，通过 {1}，失败 {2}" -f $results.Count, ($results.Count - $failed.Count), $failed.Count)
if ($failed.Count -gt 0) { $failed | ForEach-Object { W ('  失败：' + $_.Check + ' — ' + $_.Detail) } }
W ('production-readiness-done ' + $(if ($failed.Count -eq 0) { 'PASS' } else { 'FAIL' }))
if ($failed.Count -gt 0) { exit 2 }
