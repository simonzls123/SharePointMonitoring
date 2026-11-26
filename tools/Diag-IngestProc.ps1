<#
.SYNOPSIS
只读诊断：检查中心库的 SQL 采集入库存储过程（ingest.usp_ingest_sql_collector_batch_v1）
是否支持各类采集项，以及 sql_database_log_1min 等表为什么没有数据。

.DESCRIPTION
背景（2026-09-23）：`SQL_LOG_USAGE` 规则一直没有任何运行时状态，
查库发现 `sql_database_log_1min` **一行都没有**（而 sql_connection_1min 有 55 万行）。
SQL Collector 是"采集 → 存储过程直写"这条路，所以要确认两件事：
  1) 采集侧有没有把 sql_database_log 造出来（DLL/配置/模块开关）；
  2) 入库存储过程有没有处理这个类型（旧版本 sproc 会不认识 → 整批被永久拒绝并隔离）。

本脚本必须在**农场机器上以农场管理员（集成认证，sysadmin）**运行：
archive_center 账号看不到 sys.sql_modules 的 definition。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath .\tools\Diag-IngestProc.ps1 `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\diag-ingest-proc.log -LogDoneMarker diag-ingest-proc-done
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-ingest-proc.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# diag-ingest-proc " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

$cs = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
Add-Type -AssemblyName System.Data
$cn = New-Object System.Data.SqlClient.SqlConnection $cs
$cn.Open()
function Q([string]$sql, [string]$tag) {
    W ("== $tag ==")
    $cmd = $cn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = 120
    $rd = $cmd.ExecuteReader()
    $cols = @(); for ($i = 0; $i -lt $rd.FieldCount; $i++) { $cols += $rd.GetName($i) }
    W ('  列: ' + ($cols -join ' | '))
    while ($rd.Read()) {
        $vals = @(); for ($i = 0; $i -lt $rd.FieldCount; $i++) { $vals += $(if ($rd.IsDBNull($i)) { 'NULL' } else { [string]$rd.GetValue($i) }) }
        W ('  ' + ($vals -join ' | '))
    }
    $rd.Close()
}

Q @"
SELECT o.name, o.type_desc, o.modify_date, len(m.definition) AS def_len,
       CASE WHEN m.definition LIKE '%sql_database_log%' THEN 'YES' ELSE 'NO' END AS has_db_log,
       CASE WHEN m.definition LIKE '%sql_ag_replica%'   THEN 'YES' ELSE 'NO' END AS has_ag,
       CASE WHEN m.definition LIKE '%sql_deadlock%'     THEN 'YES' ELSE 'NO' END AS has_deadlock
FROM sys.objects o LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
WHERE o.name IN ('usp_ingest_sql_collector_batch_v1')
"@ '入库存储过程：是否认识这几种采集项'

Q @"
SELECT 'sql_connection_1min' t, COUNT(*) n, MAX(collect_time) last_t FROM dbo.sql_connection_1min
UNION ALL SELECT 'sql_database_log_1min', COUNT(*), MAX(collect_time) FROM dbo.sql_database_log_1min
UNION ALL SELECT 'sql_tempdb_1min', COUNT(*), MAX(collect_time) FROM dbo.sql_tempdb_1min
UNION ALL SELECT 'sql_ag_replica', COUNT(*), MAX(collect_time) FROM dbo.sql_ag_replica
UNION ALL SELECT 'sql_deadlock_1min', COUNT(*), MAX(collect_time) FROM dbo.sql_deadlock_1min
"@ '采集表行数'

$cn.Close()
W 'diag-ingest-proc-done'
