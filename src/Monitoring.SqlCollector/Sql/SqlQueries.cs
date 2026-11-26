namespace Monitoring.SqlCollector.Sql;

/// <summary>
/// SQL 采集 DMV 查询（设计文档 7.3）。只读系统视图/DMV，不触碰业务表。
/// 所有查询执行时必须设置超时（设计文档 7.3.12：5-10 秒）。
/// </summary>
public static class SqlQueries
{
    /// <summary>连接采集（7.3.3，1 分钟）。</summary>
    public const string Connections = @"
SELECT DB_NAME(s.database_id) AS database_name, s.host_name, s.login_name, s.program_name, s.status,
       COUNT(*) AS connection_count
FROM sys.dm_exec_sessions s
WHERE s.is_user_process = 1
  AND s.database_id > 0
  AND HAS_DBACCESS(DB_NAME(s.database_id)) = 1
GROUP BY DB_NAME(s.database_id), s.host_name, s.login_name, s.program_name, s.status;";

    /// <summary>活跃请求/阻塞采集（7.3.4 / 7.3.5，1 分钟）。</summary>
    public const string ActiveRequests = @"
SELECT r.session_id, DB_NAME(r.database_id) AS database_name, r.status, r.command,
       r.cpu_time, r.total_elapsed_time, r.reads, r.writes, r.logical_reads,
       r.wait_type, r.wait_time, r.blocking_session_id,
       s.host_name, s.login_name, s.program_name
FROM sys.dm_exec_requests r
JOIN sys.dm_exec_sessions s ON r.session_id = s.session_id
WHERE s.is_user_process = 1
  AND r.database_id > 0
  AND HAS_DBACCESS(DB_NAME(r.database_id)) = 1;";

    /// <summary>Wait Stats 采集（7.3.7，5 分钟，累计值做 delta）。</summary>
    public const string WaitStats = @"
SELECT wait_type, waiting_tasks_count, wait_time_ms, signal_wait_time_ms
FROM sys.dm_os_wait_stats
WHERE wait_type NOT IN (
  'SLEEP_TASK','BROKER_TASK_STOP','SQLTRACE_BUFFER_FLUSH','CLR_AUTO_EVENT','CLR_MANUAL_EVENT',
  'LAZYWRITER_SLEEP','SLEEP_SYSTEMTASK','WAITFOR','HADR_FILESTREAM_IOMGR_IOCOMPLETION',
  'CHECKPOINT_QUEUE','REQUEST_FOR_DEADLOCK_SEARCH');";

    /// <summary>数据库大小采集（7.3.8，每小时/每天）。</summary>
    public const string DatabaseSize = @"
SELECT DB_NAME(database_id) AS database_name, type_desc, SUM(size) * 8.0 / 1024 AS size_mb
FROM sys.master_files
WHERE HAS_DBACCESS(DB_NAME(database_id)) = 1
GROUP BY database_id, type_desc;";

    /// <summary>文件 I/O 采集（7.3.9，1 分钟，累计值做 delta）。</summary>
    public const string FileIo = @"
SELECT DB_NAME(vfs.database_id) AS database_name, mf.type_desc, mf.physical_name,
       vfs.num_of_reads, vfs.io_stall_read_ms, vfs.num_of_writes, vfs.io_stall_write_ms,
       vfs.size_on_disk_bytes
FROM sys.dm_io_virtual_file_stats(NULL, NULL) vfs
JOIN sys.master_files mf ON vfs.database_id = mf.database_id AND vfs.file_id = mf.file_id
WHERE HAS_DBACCESS(DB_NAME(vfs.database_id)) = 1;";

    /// <summary>备份历史采集（7.3.11，每天）。@DbNames 由已采集的 Content DB 清单参数化。</summary>
    public const string BackupHistory = @"
SELECT TOP 100 backup_set_id, database_name, backup_start_date, backup_finish_date,
       DATEDIFF(MINUTE, backup_start_date, backup_finish_date) AS duration_min,
       type, backup_size, compressed_backup_size
FROM msdb.dbo.backupset
WHERE HAS_DBACCESS(database_name) = 1
ORDER BY backup_finish_date DESC;";

    /// <summary>死锁事件读取（7.3.6）：从 system_health 默认 XE 会话读取 xml_deadlock_report。</summary>
    public const string Deadlocks = @"
SELECT CAST(target_data AS xml) AS deadlock_xml
FROM sys.dm_xe_session_targets st
JOIN sys.dm_xe_sessions s ON s.address = st.event_session_address
WHERE s.name = 'system_health' AND st.target_name = 'ring_buffer';";

    /// <summary>TempDB 文件空间使用（7.3.10）。</summary>
    public const string TempDbUsage = @"
SELECT
    SUM(total_page_count) AS total_pages,
    SUM(unallocated_extent_page_count) AS unallocated_pages,
    SUM(version_store_reserved_page_count) AS version_store_pages,
    SUM(user_object_reserved_page_count) AS user_object_pages,
    SUM(internal_object_reserved_page_count) AS internal_object_pages
FROM tempdb.sys.dm_db_file_space_usage;";

    /// <summary>
    /// 事务日志使用率（**按数据库**）。
    ///
    /// 现场缺陷（2026-09-23）：原来写的是 `SELECT ... FROM sys.dm_db_log_space_usage`
    /// —— 这个 DMV 是"当前数据库"语义，而采集器连接固定在 `master`，于是无论实例里有多少库，
    /// 采到的永远只有 master 一行（实测 sql_database_log_1min 里 database_name 全是 master）。
    /// 真正会写满日志的是 SharePoint 内容库（WSS_Content 等），也就是最该被监控的那一类，
    /// 恰恰采不到 —— SQL_LOG_USAGE 规则形同虚设。
    ///
    /// 改成用性能计数器一次拿全实例的每个库（单次查询、不需要逐库切换连接）：
    ///   Log File(s) Size (KB) / Log File(s) Used Size (KB) / Percent Log Used
    /// 并用 HAS_DBACCESS 保持"只采我有权限的库"这一既有口径（与其它按库查询一致）。
    /// </summary>
    public const string LogUsage = @"
SELECT
    d.[name] AS database_name,
    CAST(SUM(CASE WHEN pc.[counter_name] = N'Log File(s) Size (KB)'      THEN pc.[cntr_value] ELSE 0 END) AS bigint) * 1024 AS log_size_bytes,
    CAST(SUM(CASE WHEN pc.[counter_name] = N'Log File(s) Used Size (KB)' THEN pc.[cntr_value] ELSE 0 END) AS bigint) * 1024 AS log_used_bytes,
    CAST(MAX(CASE WHEN pc.[counter_name] = N'Percent Log Used'           THEN pc.[cntr_value] ELSE 0 END) AS decimal(10,2))       AS log_used_percent
FROM sys.[databases] d
JOIN sys.[dm_os_performance_counters] pc ON pc.[instance_name] = d.[name]
WHERE d.[state] = 0
  AND d.[database_id] > 4
  AND HAS_DBACCESS(d.[name]) = 1
  AND pc.[object_name] LIKE N'%:Databases%'
  AND pc.[counter_name] IN (N'Log File(s) Size (KB)', N'Log File(s) Used Size (KB)', N'Percent Log Used')
GROUP BY d.[name]
HAVING MAX(CASE WHEN pc.[counter_name] = N'Log File(s) Size (KB)' THEN pc.[cntr_value] ELSE 0 END) > 0;";

    /// <summary>
    /// Top SQL（设计文档 7.3 扩展，对标 DPA/SQL Monitor）。按 query_hash 聚合资源消耗，
    /// 取最近 24 小时累计 CPU 前 N，关联 SQL 文本与执行计划。先限制候选集，
    /// 避免在大型实例上对全部 query stats 生成 XML 执行计划导致采集超时。
    /// @TopN 由调用方拼入。
    /// </summary>
    public static string TopQueries(int topN) => $@"
SELECT TOP ({topN})
    CONVERT(varchar(64), qs.query_hash, 1) AS query_hash,
    DB_NAME(st.dbid) AS database_name,
    qs.execution_count AS execution_count,
    qs.total_worker_time/1000 AS total_worker_ms,
    qs.total_elapsed_time/1000 AS total_elapsed_ms,
    qs.total_logical_reads AS total_logical_reads,
    qs.total_logical_writes AS total_logical_writes,
    qs.total_worker_time/NULLIF(qs.execution_count,0)/1000 AS avg_worker_ms,
    qs.total_elapsed_time/NULLIF(qs.execution_count,0)/1000 AS avg_elapsed_ms,
    SUBSTRING(st.text, 1, 2000) AS sql_text,
    CAST(qp.query_plan AS nvarchar(max)) AS query_plan
FROM (
    SELECT TOP ({Math.Max(topN * 20, 200)}) *
    FROM sys.dm_exec_query_stats
    WHERE last_execution_time >= DATEADD(HOUR, -24, SYSUTCDATETIME())
    ORDER BY total_worker_time DESC
) qs
CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) st
OUTER APPLY sys.dm_exec_query_plan(qs.plan_handle) qp
WHERE st.dbid IS NOT NULL
  AND HAS_DBACCESS(DB_NAME(st.dbid)) = 1
ORDER BY total_worker_ms DESC;";

    /// <summary>缺失索引及预估收益（dm_db_missing_index_*）。</summary>
    public const string MissingIndexes = @"
SELECT TOP 50
    DB_NAME(mid.database_id) AS database_name,
    OBJECT_NAME(mid.object_id, mid.database_id) AS object_name,
    migs.avg_total_user_cost * migs.avg_user_impact * (migs.user_seeks + migs.user_scans) AS improvement_measure,
    mid.equality_columns, mid.inequality_columns, mid.included_columns
FROM sys.dm_db_missing_index_group_stats migs
JOIN sys.dm_db_missing_index_groups mig ON migs.group_handle = mig.index_group_handle
JOIN sys.dm_db_missing_index_details mid ON mig.index_handle = mid.index_handle
WHERE HAS_DBACCESS(DB_NAME(mid.database_id)) = 1
ORDER BY improvement_measure DESC;";

    /// <summary>索引碎片率（dm_db_index_physical_stats，SAMPLED 模式，仅 &gt;1000 页且碎片 &gt;15%）。</summary>
    public const string IndexFragmentation = @"
SELECT TOP 50
    DB_NAME() AS database_name,
    OBJECT_NAME(ips.object_id) AS object_name,
    i.name AS index_name,
    ips.avg_fragmentation_in_percent AS fragmentation_pct,
    ips.page_count
FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'SAMPLED') ips
JOIN sys.indexes i ON ips.object_id = i.object_id AND ips.index_id = i.index_id
WHERE ips.page_count > 1000 AND ips.avg_fragmentation_in_percent > 15 AND i.name IS NOT NULL
ORDER BY ips.avg_fragmentation_in_percent DESC;";

    /// <summary>过期统计信息（距上次更新天数最久的，行变更超阈值）。</summary>
    public const string StaleStats = @"
SELECT TOP 50
    DB_NAME() AS database_name,
    OBJECT_NAME(s.object_id) AS object_name,
    s.name AS stats_name,
    DATEDIFF(DAY, sp.last_updated, GETDATE()) AS days_since_update,
    sp.modification_counter
FROM sys.stats s
CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) sp
WHERE OBJECTPROPERTY(s.object_id, 'IsUserTable') = 1
  AND sp.modification_counter > 1000
ORDER BY days_since_update DESC;";

    /// <summary>用户数据库清单（排除系统库），用于按库执行碎片/统计信息采集。</summary>
    public const string UserDatabases = @"
SELECT name FROM sys.databases
WHERE state = 0
  AND database_id > 4
  AND name NOT IN ('SSISDB')
  AND HAS_DBACCESS([name]) = 1;";

    /// <summary>当前登录确实可连接的在线数据库，用于过滤 system_health 中的死锁 XML。</summary>
    public const string AccessibleDatabases = @"
SELECT database_id, name FROM sys.databases
WHERE state = 0
  AND HAS_DBACCESS([name]) = 1;";

    /// <summary>AlwaysOn AG 副本状态与 send/redo 队列（dm_hadr_database_replica_states）。</summary>
    public const string AgReplicaStates = @"
SELECT
    ag.name AS ag_name,
    ar.replica_server_name AS replica_server,
    DB_NAME(drs.database_id) AS database_name,
    CASE WHEN drs.is_primary_replica = 1 THEN 'PRIMARY' ELSE 'SECONDARY' END AS role,
    drs.synchronization_state_desc AS sync_state,
    drs.synchronization_health_desc AS sync_health,
    ISNULL(drs.log_send_queue_size, 0) AS send_queue_kb,
    ISNULL(drs.redo_queue_size, 0) AS redo_queue_kb
FROM sys.dm_hadr_database_replica_states drs
JOIN sys.availability_replicas ar ON drs.replica_id = ar.replica_id
JOIN sys.availability_groups ag ON ar.group_id = ag.group_id
WHERE HAS_DBACCESS(DB_NAME(drs.database_id)) = 1;";

    /// <summary>
    /// SQL Server 实例级容量指标（1 分钟）。DMV 只做单次只读查询；
    /// Buffer cache hit ratio 的分子/分母必须成对读取，不能直接使用 cntr_value。
    /// </summary>
    public const string Performance = @"
SELECT
    CAST(MAX(CASE WHEN [counter_name] = N'CPU usage %'
                       AND [object_name] LIKE N'%Workload Group Stats%'
                       AND [instance_name] = N'default'
                  THEN [cntr_value] / 100.0 END) AS decimal(10,2)) AS cpu_percent,
    CAST(MAX(CASE WHEN [counter_name] = N'Total Server Memory (KB)'
                  THEN [cntr_value] / 1024.0 END) AS bigint) AS memory_used_mb,
    CAST(MAX(CASE WHEN [counter_name] = N'Batch Requests/sec'
                  THEN [cntr_value] END) AS decimal(18,2)) AS batch_requests_raw,
    CAST(SUM(CASE WHEN [counter_name] = N'Transactions/sec'
                       AND [instance_name] <> N'_Total'
                  THEN [cntr_value] ELSE 0 END) AS decimal(18,2)) AS transactions_raw,
    CAST(MAX(CASE WHEN [counter_name] = N'SQL Compilations/sec'
                  THEN [cntr_value] END) AS decimal(18,2)) AS compilations_raw,
    CAST(MAX(CASE WHEN [counter_name] = N'SQL Re-Compilations/sec'
                  THEN [cntr_value] END) AS decimal(18,2)) AS recompilations_raw,
    CAST(
        MAX(CASE WHEN [counter_name] = N'Buffer cache hit ratio'
                 THEN [cntr_value] END) * 100.0 /
        NULLIF(MAX(CASE WHEN [counter_name] = N'Buffer cache hit ratio base'
                        THEN [cntr_value] END), 0)
        AS decimal(10,2)) AS buffer_cache_hit_ratio,
    CAST(MAX(CASE WHEN [counter_name] = N'Page life expectancy'
                  THEN [cntr_value] END) AS bigint) AS page_life_expectancy_sec,
    CAST(MAX(CASE WHEN [counter_name] = N'User Connections'
                  THEN [cntr_value] END) AS int) AS user_connections,
    CAST(MAX(CASE WHEN [counter_name] = N'Lock Waits/sec'
                  THEN [cntr_value] END) AS decimal(18,2)) AS lock_waits_raw,
    CAST(MAX(CASE WHEN [counter_name] = N'Latch Waits/sec'
                  THEN [cntr_value] END) AS decimal(18,2)) AS latch_waits_raw,
    CAST(100 - MAX(cpu.system_idle) AS decimal(10,2)) AS host_cpu_percent,
    CAST(MAX(si.physical_memory_kb) / 1024 AS bigint) AS physical_memory_mb,
    -- SQL Server 2019 has no OS available-memory DMV. This value is the
    -- instance's physical-memory commitment headroom, explicitly not OS free RAM.
    CAST((MAX(si.physical_memory_kb) - MAX(si.committed_kb)) / 1024 AS bigint) AS available_physical_memory_mb,
    (
        SELECT v.volume_mount_point, v.logical_volume_name, v.total_bytes, v.available_bytes
        FROM (
            SELECT DISTINCT v.volume_mount_point, v.logical_volume_name, v.total_bytes, v.available_bytes
            FROM sys.master_files mf
            CROSS APPLY sys.dm_os_volume_stats(mf.database_id, mf.file_id) v
            WHERE HAS_DBACCESS(DB_NAME(mf.database_id)) = 1
        ) v
        FOR JSON PATH
    ) AS volume_metrics_json
FROM sys.dm_os_performance_counters
CROSS JOIN sys.dm_os_sys_info si
OUTER APPLY
(
    SELECT TOP (1)
        TRY_CAST(CAST(record AS xml).value(
            '(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]', 'int') AS int) AS system_idle
    FROM sys.dm_os_ring_buffers
    WHERE ring_buffer_type = N'RING_BUFFER_SCHEDULER_MONITOR'
    ORDER BY timestamp DESC
) cpu
WHERE [object_name] LIKE N'SQLServer:%';";
}
