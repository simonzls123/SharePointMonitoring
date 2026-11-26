<#
.SYNOPSIS
在农场（集成认证 / sysadmin）上实证 sql\44 的幂等效果：重复备份行 + 批次重放不再 2601。

.DESCRIPTION
复现 2026-08-06 起卡死补传队列的真实场景：
  1) 读出 sql_backup_history 现状、唯一索引定义、存储过程是否为幂等版本；
  2) 构造一个批次，内含**已存在的**备份行（SPM_BackupTest 2026-08-06 15:56:52，backup_set_id=NULL，
     正是当年毒批里的那一行）+ 一行带探针标记的连接指标；
  3) 调用 ingest.usp_ingest_sql_collector_batch_v1：
       旧版本 -> 唯一索引 2601，整批回滚；
       新版本 -> 成功返回，备份行被跳过，探针行入库；
  4) 用同一 batch_id 再调一次 -> ingest_batch 幂等，不重复写入；
  5) 清理探针数据（按 batch_id 与探针 database_name 删除）。

写操作仅限：ingest_batch / sql_connection_1min 的一行探针数据，跑完即删。
#>
[CmdletBinding()]
param(
    [string]$Server = '192.0.2.6',
    [string]$Database = 'SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\verify-sql44.log'
)
$ErrorActionPreference = 'Stop'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
trap { W ("!!! 异常: " + $_.Exception.Message); exit 1 }
Set-Content -LiteralPath $LogPath -Value ("# verify sql44 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

Add-Type -AssemblyName System.Data
$cs = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"
$cn = New-Object System.Data.SqlClient.SqlConnection $cs
$cn.Open()
$probeBatch = "SELFTEST-SQL44-" + (Get-Date -Format 'yyyyMMddHHmmss')
$probeDb = "__sql44_probe__"
try {
    function Scalar([string]$sql) {
        $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 120
        try { return $c.ExecuteScalar() } finally { $c.Dispose() }
    }
    function Show([string]$sql, [string]$title) {
        W ("--- " + $title)
        $c = $cn.CreateCommand(); $c.CommandText = $sql; $c.CommandTimeout = 120
        try {
            $r = $c.ExecuteReader()
            $cols = @(); for ($i = 0; $i -lt $r.FieldCount; $i++) { $cols += $r.GetName($i) }
            W ("    " + ($cols -join ' | '))
            while ($r.Read()) {
                $vals = @(); for ($i = 0; $i -lt $r.FieldCount; $i++) { $vals += ("" + $r.GetValue($i)) }
                W ("    " + ($vals -join ' | '))
            }
            $r.Close()
        } finally { $c.Dispose() }
    }

    W ("执行身份: " + (Scalar 'SELECT SUSER_SNAME()') + "  sysadmin=" + (Scalar "SELECT IS_SRVROLEMEMBER('sysadmin')"))
    Show "SELECT name, is_unique, has_filter, filter_definition FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.sql_backup_history')" "sql_backup_history 索引"
    W ("存储过程含幂等片段 (FROM @backups b): " + (Scalar "SELECT CASE WHEN OBJECT_DEFINITION(OBJECT_ID('ingest.usp_ingest_sql_collector_batch_v1')) LIKE '%FROM @backups b%' THEN 'YES' ELSE 'NO' END"))
    Show "SELECT id, sql_server_id, database_name, backup_finish, type, backup_size, backup_set_id FROM dbo.sql_backup_history ORDER BY id" "回放前的备份行"

    # --- 构造 TVP ---
    $conn = New-Object System.Data.DataTable
    [void]$conn.Columns.Add('collect_time', [datetime])
    [void]$conn.Columns.Add('database_name', [string])
    [void]$conn.Columns.Add('host_name', [string])
    [void]$conn.Columns.Add('login_name', [string])
    [void]$conn.Columns.Add('program_name', [string])
    [void]$conn.Columns.Add('status', [string])
    [void]$conn.Columns.Add('connection_count', [int])
    [void]$conn.Rows.Add((Get-Date).ToUniversalTime(), $probeDb, 'SQL44PROBE', 'probe', 'probe', 'running', 7)

    $bk = New-Object System.Data.DataTable
    [void]$bk.Columns.Add('database_name', [string])
    [void]$bk.Columns.Add('backup_set_id', [long])
    [void]$bk.Columns.Add('backup_start', [datetime])
    [void]$bk.Columns.Add('backup_finish', [datetime])
    [void]$bk.Columns.Add('duration_minutes', [int])
    [void]$bk.Columns.Add('type', [string])
    [void]$bk.Columns.Add('backup_size', [long])
    [void]$bk.Columns.Add('compressed_size', [long])
    # 与库里 id=1 完全相同的自然键（当年毒批内容），backup_set_id 保持 NULL
    [void]$bk.Rows.Add('SPM_BackupTest', [DBNull]::Value, [datetime]'2026-08-06T15:56:52', [datetime]'2026-08-06T15:56:52', 0, 'D', [long]3170304, [DBNull]::Value)

    $empty = @{
        'SqlRequestV1'      = @('collect_time', 'database_name', 'active_requests', 'blocked_sessions', 'max_blocking_seconds', 'total_cpu_ms', 'total_elapsed_ms', 'total_reads', 'total_writes')
        'SqlWaitV1'         = @('bucket_start', 'wait_type', 'waiting_tasks_delta', 'wait_time_ms_delta', 'signal_wait_time_ms_delta')
        'SqlFileIoV1'       = @('collect_time', 'database_name', 'file_type', 'physical_name', 'read_latency_ms', 'write_latency_ms', 'size_on_disk_bytes')
        'SqlDeadlockV1'     = @('event_time', 'database_name', 'victim_process', 'application', 'host_name', 'input_buffer')
        'SqlTempDbV1'       = @('collect_time', 'total_size_bytes', 'used_bytes', 'version_store_bytes', 'user_objects_bytes', 'internal_objects_bytes', 'used_percent')
        'SqlTopQueryV1'     = @('collect_time', 'query_hash', 'database_name', 'execution_count', 'total_worker_time_ms', 'total_elapsed_time_ms', 'total_logical_reads', 'total_logical_writes', 'avg_worker_time_ms', 'avg_elapsed_time_ms', 'sql_text', 'query_plan_xml')
        'SqlIndexHealthV1'  = @('collect_time', 'database_name', 'kind', 'object_name', 'index_name', 'metric', 'detail')
        'SqlAgReplicaV1'    = @('collect_time', 'ag_name', 'replica_server', 'database_name', 'role', 'synchronization_state', 'synchronization_health', 'send_queue_kb', 'redo_queue_kb', 'estimated_data_loss_seconds')
        'SqlDatabaseLogV1'  = @('collect_time', 'database_name', 'log_size_bytes', 'log_used_bytes', 'log_used_percent')
    }
    function EmptyTable([string[]]$cols) { $t = New-Object System.Data.DataTable; foreach ($c in $cols) { [void]$t.Columns.Add($c) }; return $t }

    function CallIngest([string]$batchId) {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = 'ingest.usp_ingest_sql_collector_batch_v1'
        $cmd.CommandType = [System.Data.CommandType]::StoredProcedure
        $cmd.CommandTimeout = 120
        $p1 = $cmd.Parameters.Add('@batch_id', [System.Data.SqlDbType]::NVarChar, 100)
        $p1.Value = $batchId
        $p2 = $cmd.Parameters.Add('@collector_id', [System.Data.SqlDbType]::NVarChar, 100)
        $p2.Value = (Scalar "SELECT TOP 1 collector_id FROM dbo.sql_collector_principal WHERE principal_name = SUSER_SNAME()")
        function Tvp($name, $type, $table) {
            $p = $cmd.Parameters.Add($name, [System.Data.SqlDbType]::Structured)
            $p.TypeName = $type; $p.Value = $table
        }
        Tvp '@connections' 'ingest.SqlConnectionV1' $conn
        Tvp '@requests' 'ingest.SqlRequestV1' (EmptyTable $empty['SqlRequestV1'])
        Tvp '@waits' 'ingest.SqlWaitV1' (EmptyTable $empty['SqlWaitV1'])
        Tvp '@file_io' 'ingest.SqlFileIoV1' (EmptyTable $empty['SqlFileIoV1'])
        Tvp '@deadlocks' 'ingest.SqlDeadlockV1' (EmptyTable $empty['SqlDeadlockV1'])
        Tvp '@tempdb' 'ingest.SqlTempDbV1' (EmptyTable $empty['SqlTempDbV1'])
        Tvp '@backups' 'ingest.SqlBackupV1' $bk
        Tvp '@top_queries' 'ingest.SqlTopQueryV1' (EmptyTable $empty['SqlTopQueryV1'])
        Tvp '@index_health' 'ingest.SqlIndexHealthV1' (EmptyTable $empty['SqlIndexHealthV1'])
        Tvp '@ag_replicas' 'ingest.SqlAgReplicaV1' (EmptyTable $empty['SqlAgReplicaV1'])
        Tvp '@database_logs' 'ingest.SqlDatabaseLogV1' (EmptyTable $empty['SqlDatabaseLogV1'])
        try {
            [void]$cmd.ExecuteNonQuery()
            return 'OK'
        } catch [System.Data.SqlClient.SqlException] {
            return ('FAILED ' + $_.Exception.GetBaseException().Message)
        } finally { $cmd.Dispose() }
    }

    $bkBefore = [int](Scalar "SELECT COUNT(*) FROM dbo.sql_backup_history")
    $connBefore = [int](Scalar "SELECT COUNT(*) FROM dbo.sql_connection_1min WHERE database_name = N'$probeDb'")
    W ""
    W ("调用 1（重复备份行 + 探针连接行），batch=" + $probeBatch)
    W ("  结果: " + (CallIngest $probeBatch))
    $bkAfter = [int](Scalar "SELECT COUNT(*) FROM dbo.sql_backup_history")
    $connAfter = [int](Scalar "SELECT COUNT(*) FROM dbo.sql_connection_1min WHERE database_name = N'$probeDb'")
    W ("  备份行 {0} -> {1}（期望不变：重复行被跳过）" -f $bkBefore, $bkAfter)
    W ("  探针连接行 {0} -> {1}（期望 +1：同批其他指标正常入库）" -f $connBefore, $connAfter)

    W ""
    W "调用 2（同一 batch_id 重放，验证 ingest_batch 幂等）"
    W ("  结果: " + (CallIngest $probeBatch))
    $connAfter2 = [int](Scalar "SELECT COUNT(*) FROM dbo.sql_connection_1min WHERE database_name = N'$probeDb'")
    W ("  探针连接行 {1} 次调用后 = {0}（期望不变）" -f $connAfter2, 2)

    $ok = ($bkAfter -eq $bkBefore) -and ($connAfter -eq $connBefore + 1) -and ($connAfter2 -eq $connAfter)
    W ""
    W ("结论: " + $(if ($ok) { 'PASS —— 备份重复行不再 2601，批次幂等' } else { 'FAIL —— 行为与预期不符' }))
} finally {
    try {
        $c = $cn.CreateCommand()
        $c.CommandText = "DELETE FROM dbo.sql_connection_1min WHERE database_name = N'$probeDb'; DELETE FROM dbo.ingest_batch WHERE batch_id = N'$probeBatch';"
        $c.CommandTimeout = 120
        W ("清理探针数据：受影响 " + $c.ExecuteNonQuery() + " 行")
        $c.Dispose()
    } catch { W ("清理失败: " + $_.Exception.Message) }
    $cn.Close(); $cn.Dispose()
}
W "verify-sql44-done"
