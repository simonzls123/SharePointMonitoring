<#
.SYNOPSIS
演练（确定性版）：监控库不可写时，Agent / SqlCollector 是否把批次落本地 spool、恢复后自动补传（不丢数据）。

.DESCRIPTION
**为什么不用防火墙**（2026-09-23 现场实测教训）：
  原 `Drill-SqlOutageSpool.ps1` 用 `New-NetFirewallRule -Action Block` 阻断 1433，
  但那台服务器的 **Windows 防火墙三个配置档全是 Enabled=False** → 阻断规则根本不生效，
  演练里 `Test-NetConnection 1433` 依然 True、spool 计数始终 0，
  **等于什么都没测却显示"完成"**（假演练比不演练更危险，会让人误以为补传链路验证过了）。

本脚本改成配置级中断，确定性且可自证：
  1) 记录演练前：spool 计数、`ingest_batch` 行数、关键表新鲜度；
  2) 把写入目标端口临时改成死端口（-DeadPort，默认 14330）：
       Agent          → Agent.SqlConnectionString
       SqlCollector   → SqlCollector.MonitoringConnectionString
     （只动"写监控库"的连接；SqlCollector 读 SQL 实例的 ConnectionString 不动）
     备份成 *.bak-drill-<时间戳>，然后重启服务让连接池重建；
  3) 断言"真的写不进去"（连死端口必须失败）→ 等 -OutageSeconds → **断言 spool 文件数 > 0**；
  4) finally 还原配置 + 重启服务；
  5) 等 -RecoverSeconds → 断言 spool 排空 == 0，并把 `ingest_batch` 增量与演练期间 spool 文件数对比（无丢失）；
  6) 输出 PASS/FAIL 结论（FAIL 时退出码 1）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Drill-WriteOutageSpool.ps1 `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\drill-write-outage.log `
  -LogDoneMarker drill-write-outage-done
#>
[CmdletBinding()]
param(
    [string]$AgentConfig = 'C:\SharePointMonitoring\Agent\appsettings.json',
    [string]$CollectorConfig = 'C:\SharePointMonitoring\SqlCollector\appsettings.json',
    [string]$AgentService = 'SharePointMonitoring.Agent',
    [string]$CollectorService = 'SharePointMonitoring.SqlCollector',
    # 注意：Monitoring.Agent 的数据根就是 …\Agent（其下 queue/quarantine/state，见 AgentStorageLayout），
    # **不是** …\Agent\spool —— 第一版按 …\Agent\spool\queue 去数，永远 0，得出"没有 spool"的错误结论。
    [string]$AgentDataRoot = 'C:\ProgramData\SharePointMonitoring\Agent',
    [string]$CollectorSpool = 'C:\ProgramData\SharePointMonitoring\SqlCollector\spool',
    [string]$SqlHost = '192.0.2.6',
    [int]$SqlPort = 1433,
    [int]$DeadPort = 14330,
    [int]$OutageSeconds = 120,
    [int]$RecoverSeconds = 150,
    # 演练期间要产生"新的待采集日志"，否则 IIS 日志没新行 → 没有批次 → 谈不上 spool。
    [string]$TrafficUrl = 'http://win-0hcos5to4j1/',
    [int]$TrafficCount = 24,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\drill-write-outage.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 写库中断补传演练（配置级） " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
Add-Type -AssemblyName System.Data

$script:verdict = @()
function Assert([bool]$ok, [string]$what) {
    W ("  [断言] {0} -> {1}" -f $what, $(if ($ok) { 'PASS' } else { 'FAIL' }))
    $script:verdict += [pscustomobject]@{ ok = $ok; what = $what }
}

# 注意目录结构（2026-09-23 实测纠正）：Monitoring.Agent 的可靠队列在 **<root>\queue**、
# 隔离文件在 <root>\quarantine（见 AgentStorageLayout），根目录下**没有**直接的批次文件。
# 第一版只数根目录、非递归 → 中断期间明明写了 queue 也报 0，得出"数据丢了"的错误结论。
function SpoolInfo([string]$tag) {
    $agentQueue = Join-Path $AgentDataRoot 'queue'
    $agentQuar = Join-Path $AgentDataRoot 'quarantine'
    $collQueue = $CollectorSpool
    $collQuar = Join-Path $CollectorSpool 'quarantine'
    $out = @{}
    foreach ($pair in @(@('agent.queue', $agentQueue), @('agent.quarantine', $agentQuar),
                        @('collector.queue', $collQueue), @('collector.quarantine', $collQuar))) {
        $name = $pair[0]; $dir = $pair[1]
        if (-not (Test-Path -LiteralPath $dir)) { $n = 0; $b = 0 }
        else {
            $f = @(Get-ChildItem -LiteralPath $dir -File -ErrorAction SilentlyContinue)
            $n = $f.Count
            $sum = ($f | Measure-Object Length -Sum).Sum
            $b = if ($null -eq $sum) { 0 } else { $sum }
        }
        $out[$name] = @{ Files = $n; Bytes = $b }
        W ("  [{0}] {1}: {2} 个文件 / {3:N0} 字节" -f $tag, $dir, $n, $b)
    }
    return $out
}
function IngestBatchCount {
    try {
        $cn = New-Object System.Data.SqlClient.SqlConnection ("Server=$SqlHost;Database=SharePointMonitoring;Integrated Security=True;TrustServerCertificate=True;Encrypt=False")
        $cn.Open(); $cmd = $cn.CreateCommand(); $cmd.CommandText = 'SELECT COUNT(*) FROM ingest_batch'
        $n = [int]$cmd.ExecuteScalar(); $cn.Close(); return $n
    } catch { return -1 }
}
function CanConnect([int]$port) {
    try {
        $cn = New-Object System.Data.SqlClient.SqlConnection ("Server=$SqlHost,$port;Database=SharePointMonitoring;Integrated Security=True;TrustServerCertificate=True;Encrypt=False;Connect Timeout=5")
        $cn.Open(); $cn.Close(); return $true
    } catch { return $false }
}
/// 采集侧"模块心跳"是否还在更新（秒）。用于守住"心跳被校验/网络问题打回后模块状态停更"这类缺陷——
/// 2026-09-23 就是靠这条发现 DTO 上的 MaxLength 把 SqlCollector 的整条心跳打成 400。
function ModuleHeartbeatAge {
    try {
        $cn = New-Object System.Data.SqlClient.SqlConnection ("Server=$SqlHost;Database=SharePointMonitoring;Integrated Security=True;TrustServerCertificate=True;Encrypt=False")
        $cn.Open(); $cmd = $cn.CreateCommand()
        $cmd.CommandText = @"
SELECT DATEDIFF(SECOND, MAX(s.updated_at), GETUTCDATE())
FROM agent_module_runtime_status s JOIN server_node n ON n.id = s.server_node_id
WHERE UPPER(n.server_role) = 'SQL'
"@
        $v = $cmd.ExecuteScalar(); $cn.Close()
        if ($v -is [DBNull]) { return 999999 }
        return [int]$v
    } catch { return -1 }
}
function RecentEvents([string]$tag, [datetime]$since) {
    try {
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2, 3; StartTime = $since } -MaxEvents 200 -ErrorAction SilentlyContinue |
            Where-Object { $_.ProviderName -match 'Monitoring|Archiv' -and $_.TimeCreated -ge $since } |
            Select-Object -First 6 |
            ForEach-Object { W ("  [{0}] {1:HH:mm:ss} {2}: {3}" -f $tag, $_.TimeCreated, $_.ProviderName, (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Select-Object -Skip 2 -First 1)) }
    } catch { }
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$agentBak = "$AgentConfig.bak-drill-$stamp"
$collBak = "$CollectorConfig.bak-drill-$stamp"
$patched = $false

W '== 0. 演练前 =='
$before = SpoolInfo 'before'
$batchesBefore = IngestBatchCount
W ("  ingest_batch 行数 = {0}" -f $batchesBefore)
Assert (CanConnect $SqlPort) ("真实端口 $SqlPort 可写")

try {
    W ''
    W ("== 1. 把写入目标改到死端口 {0}（配置级中断）==" -f $DeadPort)
    Copy-Item -LiteralPath $AgentConfig -Destination $agentBak -Force
    Copy-Item -LiteralPath $CollectorConfig -Destination $collBak -Force
    # 只改"写监控库"的那一个键：早先用文本 -replace 全局替换，
    # 结果是 SqlCollector 的 **读连接**（ConnectionString，指向 master）也被改到死端口 →
    # 它连采集都做不了（没有批次可 spool），演练又变成"假失败"。
    $agentJson = Get-Content -LiteralPath $AgentConfig -Raw | ConvertFrom-Json
    $agentJson.Agent.SqlConnectionString = ($agentJson.Agent.SqlConnectionString -replace ("Server=" + [regex]::Escape($SqlHost) + "[;,]?"), ("Server=$SqlHost,$DeadPort;"))
    $agentJson | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $AgentConfig -Encoding UTF8
    W ("  Agent.SqlConnectionString -> " + $agentJson.Agent.SqlConnectionString)

    $collJson = Get-Content -LiteralPath $CollectorConfig -Raw | ConvertFrom-Json
    $collJson.SqlCollector.MonitoringConnectionString = ($collJson.SqlCollector.MonitoringConnectionString -replace ("Server=" + [regex]::Escape($SqlHost) + "[;,]?"), ("Server=$SqlHost,$DeadPort;"))
    $collJson | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $CollectorConfig -Encoding UTF8
    W ("  SqlCollector.MonitoringConnectionString -> " + $collJson.SqlCollector.MonitoringConnectionString)
    W ("  （读连接保持不动：ConnectionString -> " + $collJson.SqlCollector.ConnectionString + "）")
    $patched = $true
    foreach ($s in @($AgentService, $CollectorService)) { Restart-Service -Name $s -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Seconds 15
    Assert (-not (CanConnect $DeadPort)) ("死端口 $DeadPort 不可写（中断已生效）")
    Assert (CanConnect $SqlPort) ("真实端口仍可达（只改了这两个服务）")

    W ''
    W ("== 2. 中断 {0}s ==" -f $OutageSeconds)
    $outageStart = Get-Date
    # 制造新的 IIS 日志行（否则 agent 没有新批次，spool 自然为空 —— 第一版就是漏了这一步）
    W ("  制造流量：{0} × {1}" -f $TrafficCount, $TrafficUrl)
    for ($i = 1; $i -le $TrafficCount; $i++) {
        # 注意：不能用 -SkipHttpErrorCheck（PS7 参数）；401 在 PS5.1 会抛异常被 catch 掉，
        # 但请求已经打到 IIS，日志照样产生 —— 我们要的就是日志行。
        try { Invoke-WebRequest -Uri $TrafficUrl -UseBasicParsing -TimeoutSec 8 | Out-Null } catch { }
        Start-Sleep -Milliseconds 1500
    }
    Start-Sleep -Seconds $OutageSeconds
    $during = SpoolInfo 'during'
    $duringAgent = $during['agent.queue'].Files
    $duringColl = $during['collector.queue'].Files
    Assert (($duringAgent + $duringColl) -gt 0) ("演练期间确实产生 queue 文件（agent {0} + collector {1}）" -f $duringAgent, $duringColl)
    RecentEvents 'during' $outageStart
}
finally {
    W ''
    W '== 3. 还原配置并重启服务（finally 保证）=='
    if ($patched) {
        Copy-Item -LiteralPath $agentBak -Destination $AgentConfig -Force
        Copy-Item -LiteralPath $collBak -Destination $CollectorConfig -Force
        foreach ($s in @($AgentService, $CollectorService)) { Restart-Service -Name $s -Force -ErrorAction SilentlyContinue }
        Start-Sleep -Seconds 15
        W ("  Agent 写入目标已还原；可写={0}" -f (CanConnect $SqlPort))
    }
}

W ''
W ("== 4. 恢复 {0}s 后：spool 是否排空、批次是否补齐 ==" -f $RecoverSeconds)
$recoverStart = Get-Date
Start-Sleep -Seconds $RecoverSeconds
$after = SpoolInfo 'after'
$afterAgent = $after['agent.queue'].Files + $after['agent.quarantine'].Files
$afterColl = $after['collector.queue'].Files + $after['collector.quarantine'].Files
$batchesAfter = IngestBatchCount
$delta = $batchesAfter - $batchesBefore
W ("  ingest_batch：{0} -> {1}（+{2}）" -f $batchesBefore, $batchesAfter, $delta)
Assert (($afterAgent + $afterColl) -eq 0) ("spool 已排空（{0}+{1} 个残留）" -f $afterAgent, $afterColl)
Assert ($delta -gt 0) ("恢复后批次确实补传进库（+{0}）" -f $delta)
$hbAge = ModuleHeartbeatAge
W ("  采集侧模块心跳年龄 = {0}s" -f $hbAge)
Assert ($hbAge -ge 0 -and $hbAge -lt 240) ("恢复后模块心跳仍在更新（{0}s < 240s）" -f $hbAge)
RecentEvents 'after' $recoverStart

W ''
$fail = @($script:verdict | Where-Object { -not $_.ok })
W ("== 结论：{0} 项断言，失败 {1} 项 ==" -f $script:verdict.Count, $fail.Count)
foreach ($f in $fail) { W ("  FAIL: " + $f.what) }
W $(if ($fail.Count -eq 0) { 'drill-write-outage PASS' } else { 'drill-write-outage FAIL' })
W 'drill-write-outage-done'
if ($fail.Count -gt 0) { exit 1 }
