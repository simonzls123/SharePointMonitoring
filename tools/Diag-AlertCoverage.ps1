<#
.SYNOPSIS
只读：审计"33 条内置预警规则到底有没有真的在评估"，找出停摆/静默跳过的规则。

.DESCRIPTION
背景（2026-09-23）：本项目已连续发现 4 条"页面 enabled=True、实际从不评估"的规则
（HEALTH_CRITICAL / TIMER_JOB_FAILED / PAGE_P95_SLOW / PAGE_REQ_BASELINE），
根因都是"取数口径不匹配 → 整轮 return"。这类问题从页面上看不出来，必须按库里的
alert_runtime_state.last_evaluated_at 判断。

本脚本输出三张表：
  1) 每条规则的运行时状态数 / 最近一次评估时间 / 距今多久 / 是否判定为停摆；
  2) 完全没有运行时状态的规则（= 一次都没评估过，或只在特定条件下才建状态）；
  3) 当前开放告警（顺带核对是否与规则状态一致）。

判定口径（可调 -StaleMinutes）：
  · last_evaluated_at 距今 > StaleMinutes（默认 90）→ 标 ⚠ 停摆/未评估；
  · 无状态 + 无告警 → 标 ·（正常：从来没触发过，也没有历史要收敛）。
  说明：日更类规则（SITE_SIZE/CONTENT_DB_SIZE）天然按天推进，给它们留足窗口。

.EXAMPLE
.\Diag-AlertCoverage.ps1
.\Diag-AlertCoverage.ps1 -StaleMinutes 30
#>
[CmdletBinding()]
param(
    [int]$StaleMinutes = 90,
    [string]$SqlExecPath = (Join-Path $PSScriptRoot 'Sql-Exec.ps1'),
    [string]$LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'runtime\diag-alert-coverage.log')
)
$ErrorActionPreference = 'Stop'
try { New-Item -ItemType Directory -Force -Path (Split-Path -Parent $LogPath) | Out-Null } catch { }
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# diag alert coverage " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

function Invoke-Sql([string]$q, [string]$tag) {
    $log = Join-Path (Split-Path -Parent $LogPath) ("diag-alert-coverage-$tag.log")
    # 全流重定向：Sql-Exec 内部用 Write-Host 打印，不重定向会在控制台刷出整段 SQL。
    & $SqlExecPath -Query $q -LogPath $log *> $null
    return (Get-Content -LiteralPath $log -Encoding UTF8)
}

W ("== 1) 每条规则的评估覆盖（判定线 {0} 分钟；库里时间是 UTC）==" -f $StaleMinutes)
$q1 = @"
SELECT r.rule_code,
       r.enabled,
       COUNT(s.id) AS states,
       MAX(s.last_evaluated_at) AS last_eval,
       DATEDIFF(MINUTE, MAX(s.last_evaluated_at), GETUTCDATE()) AS age_min
FROM alert_rule r
LEFT JOIN alert_runtime_state s ON s.rule_id = r.id
GROUP BY r.rule_code, r.enabled
ORDER BY age_min DESC, r.rule_code
"@
$rows = Invoke-Sql $q1 'rules'
$stale = New-Object System.Collections.Generic.List[string]
$noState = New-Object System.Collections.Generic.List[string]
$lineNo = 0
foreach ($line in $rows) {
    if ($line -match '^列:' -or $line -match '^-+$' -or $line -match '^SQL:' -or $line -match 'sql-exec') { continue }
    if ($line -match '^\s*(\S+)\s*\|\s*(True|False)\s*\|\s*(\d+)\s*\|\s*(NULL|\d{2}/\d{2}/\d{4} \d{2}:\d{2}:\d{2})\s*\|\s*(NULL|-?\d+)') {
        $rule = $Matches[1]; $states = [int]$Matches[3]; $last = $Matches[4]; $age = $Matches[5]
        $flag = ''
        if ($states -eq 0) { $flag = '· 无历史状态'; $noState.Add($rule) }
        elseif ($age -eq 'NULL') { $flag = '⚠ 无评估时间' }
        elseif ([int]$age -gt $StaleMinutes) { $flag = '⚠ 超过判定线（可能停摆/静默跳过）'; $stale.Add(("{0}（{1} 分钟）" -f $rule, $age)) }
        else { $flag = 'OK' }
        W ("  {0,-30} enabled={1,-5} 状态={2,-3} 最近={3} 距今={4,6} 分钟  {5}" -f $rule, $Matches[2], $states, $last, $age, $flag)
        $lineNo++
    }
}

W ''
W ("== 2) 结论：规则 {0} 条；超期 {1} 条；无状态 {2} 条 ==" -f $lineNo, $stale.Count, $noState.Count)
if ($stale.Count -gt 0) { foreach ($s in $stale) { W ('  ⚠ ' + $s) } } else { W '  ✅ 没有超期规则' }
if ($noState.Count -gt 0) { W ('  · 无状态：' + ($noState -join ', ')) }

W ''
W '== 3) 当前开放告警 =='
$q3 = @"
SELECT a.id, r.rule_code, a.alert_level, a.object_type, a.object_name, a.first_triggered_at, LEFT(a.current_value, 80) AS v
FROM alert_event a JOIN alert_rule r ON r.id = a.rule_id
WHERE a.status NOT IN ('Closed','Resolved') ORDER BY a.last_triggered_at DESC
"@
foreach ($line in (Invoke-Sql $q3 'open')) {
    if ($line -match '^列:' -or $line -match '^SQL:' -or $line -match 'sql-exec') { continue }
    if ($line -match '^\s+') { W ('  ' + $line.Trim()) }
}
W 'diag-alert-coverage-done'
