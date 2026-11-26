-- ============================================================
-- Upgrade 44: SqlCollector 备份历史幂等化 + 解锁补传毒批（生产实证 2026-09-22）
--
-- 现场症状：SqlCollector 自 2026-08-06 起每轮都写事件日志
--   "SQL 指标批量入库失败（第 3/3 次，Transient，错误 2601）"
-- 且 spool 目录下 25 个批次（8/6-8/7）再也没补传成功。根因三条：
--   (1) 备份段是裸 INSERT，重复采集 / 批次重放会撞唯一索引；
--   (2) ux_sql_backup_history_natural 无筛选，backup_set_id 为 NULL 的旧行与幂等键无法共存；
--   (3) writer 把 2601 当 Transient，补传循环永远卡在队头，队列永不前进。
-- 本脚本修 (1)(2)；(3) 由 Monitoring.SqlCollector 代码同步修正（2601/2627 判永久并隔离）。
-- 依赖链：usp_ingest_sql_collector_batch_v1 -> ingest.SqlBackupV1，需先 DROP 存储过程再重建类型。
-- 幂等可重跑；除备份段外其余语句与 sql/31 逐字一致，并补回 DROP/CREATE 丢掉的授权。
-- ============================================================
SET XACT_ABORT ON;
GO

-- 1. 清理自然键重复（保留最小 id），否则筛选唯一索引建不出来。
;WITH d AS (
    SELECT [id], ROW_NUMBER() OVER (
        PARTITION BY [sql_server_id],[database_name],[backup_finish],[type],[backup_size]
        ORDER BY [id]) AS rn
    FROM [dbo].[sql_backup_history]
    WHERE [backup_set_id] IS NULL
)
DELETE FROM d WHERE rn > 1;
GO

-- 2. 自然键唯一索引只约束无 backup_set_id 的历史行；有 set_id 的行交给 ux_sql_backup_history_set。
IF EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ux_sql_backup_history_natural' AND [object_id] = OBJECT_ID(N'dbo.sql_backup_history'))
    DROP INDEX [ux_sql_backup_history_natural] ON [dbo].[sql_backup_history];
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name] = N'ux_sql_backup_history_natural' AND [object_id] = OBJECT_ID(N'dbo.sql_backup_history'))
    CREATE UNIQUE INDEX [ux_sql_backup_history_natural]
        ON [dbo].[sql_backup_history]([sql_server_id],[database_name],[backup_finish],[type],[backup_size])
        WHERE [backup_set_id] IS NULL;
GO

-- 3. 重建备份 TVP 与入库存储过程（其余语句与 sql/31 逐字一致）。
IF OBJECT_ID(N'[ingest].[usp_ingest_sql_collector_batch_v1]', N'P') IS NOT NULL
    DROP PROCEDURE [ingest].[usp_ingest_sql_collector_batch_v1];
GO

IF TYPE_ID(N'ingest.SqlBackupV1') IS NOT NULL
    DROP TYPE [ingest].[SqlBackupV1];
GO

CREATE TYPE [ingest].[SqlBackupV1] AS TABLE
(
    [database_name] nvarchar(200) NOT NULL,
    [backup_set_id] bigint NULL,
    [backup_start] datetime2 NOT NULL,
    [backup_finish] datetime2 NOT NULL,
    [duration_minutes] int NOT NULL,
    [type] nvarchar(20) NOT NULL,
    [backup_size] bigint NOT NULL,
    [compressed_size] bigint NULL
);
GO

CREATE OR ALTER PROCEDURE [ingest].[usp_ingest_sql_collector_batch_v1]
    @batch_id nvarchar(100),
    @collector_id nvarchar(100),
    @connections [ingest].[SqlConnectionV1] READONLY,
    @requests [ingest].[SqlRequestV1] READONLY,
    @waits [ingest].[SqlWaitV1] READONLY,
    @file_io [ingest].[SqlFileIoV1] READONLY,
    @deadlocks [ingest].[SqlDeadlockV1] READONLY,
    @tempdb [ingest].[SqlTempDbV1] READONLY,
    @backups [ingest].[SqlBackupV1] READONLY,
    @top_queries [ingest].[SqlTopQueryV1] READONLY,
    @index_health [ingest].[SqlIndexHealthV1] READONLY,
    @ag_replicas [ingest].[SqlAgReplicaV1] READONLY,
    @database_logs [ingest].[SqlDatabaseLogV1] READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @principal_name nvarchar(256) = ORIGINAL_LOGIN();
    DECLARE @bound_collector_id nvarchar(100);
    DECLARE @sql_server_id bigint;

    SELECT
        @bound_collector_id = p.[collector_id],
        @sql_server_id = p.[server_node_id]
    FROM [dbo].[sql_collector_principal] p
    INNER JOIN [dbo].[server_node] s ON s.[id] = p.[server_node_id]
    WHERE p.[principal_name] = @principal_name
      AND p.[enabled] = 1
      AND UPPER(s.[server_role]) = N'SQL';

    IF @sql_server_id IS NULL
        THROW 51160, N'当前 SQL 登录未绑定到有效 SQL ServerNode', 1;
    IF @bound_collector_id <> @collector_id
        THROW 51161, N'批次 CollectorId 与 SQL 登录授权身份不一致', 1;
    IF NULLIF(LTRIM(RTRIM(@batch_id)), N'') IS NULL OR LEN(@batch_id) > 100
        THROW 51170, N'batch_id 为空或超出 100 字符', 1;

    DECLARE @record_count_big bigint =
        (SELECT COUNT_BIG(*) FROM @connections)
        + (SELECT COUNT_BIG(*) FROM @requests)
        + (SELECT COUNT_BIG(*) FROM @waits)
        + (SELECT COUNT_BIG(*) FROM @file_io)
        + (SELECT COUNT_BIG(*) FROM @deadlocks)
        + (SELECT COUNT_BIG(*) FROM @tempdb)
        + (SELECT COUNT_BIG(*) FROM @backups)
        + (SELECT COUNT_BIG(*) FROM @top_queries)
        + (SELECT COUNT_BIG(*) FROM @index_health)
        + (SELECT COUNT_BIG(*) FROM @ag_replicas)
        + (SELECT COUNT_BIG(*) FROM @database_logs);

    IF @record_count_big < 1 OR @record_count_big > 100000
        THROW 51171, N'单批记录数必须在 1 到 100000 之间', 1;
    IF EXISTS (SELECT 1 FROM @connections WHERE [connection_count] < 0)
       OR EXISTS (SELECT 1 FROM @requests WHERE [active_requests] < 0 OR [blocked_sessions] < 0)
       OR EXISTS (SELECT 1 FROM @file_io WHERE [size_on_disk_bytes] < 0)
       OR EXISTS (SELECT 1 FROM @tempdb WHERE [total_size_bytes] < 0 OR [used_bytes] < 0)
       OR EXISTS (SELECT 1 FROM @backups WHERE [backup_size] < 0)
       OR EXISTS (SELECT 1 FROM @database_logs WHERE [log_size_bytes] < 0 OR [log_used_bytes] < 0 OR [log_used_percent] < 0 OR [log_used_percent] > 100)
        THROW 51172, N'SQL 指标批次包含无效负数', 1;

    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @lock_result int;
        DECLARE @lock_resource nvarchar(255) = N'SqlCollectorIngest:' + @bound_collector_id;
        EXEC @lock_result = sys.sp_getapplock
            @Resource = @lock_resource,
            @LockMode = N'Exclusive',
            @LockOwner = N'Transaction',
            @LockTimeout = 5000;
        IF @lock_result < 0
            THROW 51180, N'无法获得 SqlCollector 入库事务锁，请稍后重试', 1;

        IF EXISTS (SELECT 1 FROM [dbo].[ingest_batch] WITH (UPDLOCK, HOLDLOCK) WHERE [batch_id] = @batch_id)
        BEGIN
            COMMIT TRANSACTION;
            RETURN;
        END

        INSERT INTO [dbo].[sql_connection_1min]
            ([collect_time],[sql_server_id],[database_name],[host_name],[login_name],[program_name],[status],[connection_count])
        SELECT [collect_time],@sql_server_id,[database_name],[host_name],[login_name],[program_name],[status],[connection_count]
        FROM @connections;

        INSERT INTO [dbo].[sql_request_1min]
            ([collect_time],[sql_server_id],[database_name],[active_requests],[blocked_sessions],[max_blocking_seconds],
             [total_cpu_ms],[total_elapsed_ms],[total_reads],[total_writes])
        SELECT [collect_time],@sql_server_id,[database_name],[active_requests],[blocked_sessions],[max_blocking_seconds],
               [total_cpu_ms],[total_elapsed_ms],[total_reads],[total_writes]
        FROM @requests;

        INSERT INTO [dbo].[sql_wait_delta_5min]
            ([bucket_start],[sql_server_id],[wait_type],[waiting_tasks_delta],[wait_time_ms_delta],[signal_wait_time_ms_delta])
        SELECT [bucket_start],@sql_server_id,[wait_type],[waiting_tasks_delta],[wait_time_ms_delta],[signal_wait_time_ms_delta]
        FROM @waits;

        INSERT INTO [dbo].[sql_file_io_1min]
            ([collect_time],[sql_server_id],[database_name],[file_type],[physical_name],[read_latency_ms],[write_latency_ms],[size_on_disk_bytes])
        SELECT [collect_time],@sql_server_id,[database_name],[file_type],[physical_name],[read_latency_ms],[write_latency_ms],[size_on_disk_bytes]
        FROM @file_io;

        INSERT INTO [dbo].[sql_deadlock_1min]
            ([event_time],[sql_server_id],[database_name],[victim_process],[application],[host_name],[input_buffer])
        SELECT [event_time],@sql_server_id,[database_name],[victim_process],[application],[host_name],[input_buffer]
        FROM @deadlocks;

        INSERT INTO [dbo].[sql_tempdb_1min]
            ([collect_time],[sql_server_id],[total_size_bytes],[used_bytes],[version_store_bytes],[user_objects_bytes],
             [internal_objects_bytes],[used_percent])
        SELECT [collect_time],@sql_server_id,[total_size_bytes],[used_bytes],[version_store_bytes],[user_objects_bytes],
               [internal_objects_bytes],[used_percent]
        FROM @tempdb;

        -- R44 幂等：spool 补传重放同一批次、或重复采集同一备份时，跳过已入库行。
        -- 否则 ux_sql_backup_history_set（set_id 非空）/ ux_sql_backup_history_natural 会抛 2601，
        -- 整批事务回滚后毒批永久卡住补传队列（现场 2026-08-06 起积压 25 批）。
        INSERT INTO [dbo].[sql_backup_history]
            ([sql_server_id],[database_name],[backup_set_id],[backup_start],[backup_finish],[duration_minutes],[type],[backup_size],[compressed_size])
        SELECT @sql_server_id,b.[database_name],b.[backup_set_id],b.[backup_start],b.[backup_finish],b.[duration_minutes],b.[type],b.[backup_size],b.[compressed_size]
        FROM @backups b
        WHERE NOT EXISTS (
            SELECT 1 FROM [dbo].[sql_backup_history] h WITH (UPDLOCK, HOLDLOCK)
            WHERE h.[sql_server_id] = @sql_server_id
              AND ((b.[backup_set_id] IS NOT NULL AND h.[backup_set_id] = b.[backup_set_id])
                   OR (b.[backup_set_id] IS NULL AND h.[backup_set_id] IS NULL
                       AND h.[database_name] = b.[database_name]
                       AND h.[backup_finish] = b.[backup_finish]
                       AND h.[type] = b.[type]
                       AND h.[backup_size] = b.[backup_size])));

        INSERT INTO [dbo].[sql_top_query]
            ([collect_time],[sql_server_id],[query_hash],[database_name],[execution_count],[total_worker_time_ms],
             [total_elapsed_time_ms],[total_logical_reads],[total_logical_writes],[avg_worker_time_ms],[avg_elapsed_time_ms],
             [sql_text],[query_plan_xml])
        SELECT [collect_time],@sql_server_id,[query_hash],[database_name],[execution_count],[total_worker_time_ms],
               [total_elapsed_time_ms],[total_logical_reads],[total_logical_writes],[avg_worker_time_ms],[avg_elapsed_time_ms],
               [sql_text],[query_plan_xml]
        FROM @top_queries;

        INSERT INTO [dbo].[sql_index_health]
            ([collect_time],[sql_server_id],[database_name],[kind],[object_name],[index_name],[metric],[detail])
        SELECT [collect_time],@sql_server_id,[database_name],[kind],[object_name],[index_name],[metric],[detail]
        FROM @index_health;

        INSERT INTO [dbo].[sql_ag_replica]
            ([collect_time],[sql_server_id],[ag_name],[replica_server],[database_name],[role],[synchronization_state],
             [synchronization_health],[send_queue_kb],[redo_queue_kb],[estimated_data_loss_seconds])
        SELECT [collect_time],@sql_server_id,[ag_name],[replica_server],[database_name],[role],[synchronization_state],
               [synchronization_health],[send_queue_kb],[redo_queue_kb],[estimated_data_loss_seconds]
        FROM @ag_replicas;

        INSERT INTO [dbo].[sql_database_log_1min]
            ([collect_time],[sql_server_id],[database_name],[log_size_bytes],[log_used_bytes],[log_used_percent])
        SELECT [collect_time],@sql_server_id,[database_name],[log_size_bytes],[log_used_bytes],[log_used_percent]
        FROM @database_logs;

        INSERT INTO [dbo].[ingest_batch]([batch_id],[agent_id],[received_at],[record_count])
        VALUES (@batch_id,@bound_collector_id,SYSUTCDATETIME(),CONVERT(int,@record_count_big));

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlDatabaseLogV1] TO [monitoring_sql_collector_ingest];

-- 4. 补回 DROP/CREATE 丢掉的显式授权（生产独立登录必需）。
IF DATABASE_PRINCIPAL_ID(N'monitoring_sql_collector_ingest') IS NULL
    CREATE ROLE [monitoring_sql_collector_ingest] AUTHORIZATION [dbo];
GO

GRANT EXECUTE ON OBJECT::[ingest].[usp_ingest_sql_collector_batch_v1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlConnectionV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlRequestV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlWaitV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlFileIoV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlDeadlockV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlTempDbV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlBackupV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlTopQueryV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlIndexHealthV1] TO [monitoring_sql_collector_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[SqlAgReplicaV1] TO [monitoring_sql_collector_ingest];
GO
GO