-- ============================================================
-- Upgrade 31: sql_backup_history.backup_set_id（PRD 附录 A P0：备份历史幂等键）
-- backup_set_id 为 msdb.dbo.backupset 的权威唯一键；watermark 加 backup_set_id
-- 自然唯一索引保留（旧行无 backup_set_id），新行以 (sql_server_id, backup_set_id) 幂等。
-- 依赖链：usp_ingest_sql_collector_batch_v1 → ingest.SqlBackupV1，
-- 需先 DROP 存储过程再重建类型（SQL Server 不支持 ALTER TYPE 加列）。
-- 注意：本脚本从 sql/28 的最终 SP（含 R4 分支）重建；执行后不要再运行旧 27/28。
-- 幂等可重跑。
-- ============================================================
SET XACT_ABORT ON;
GO

IF COL_LENGTH('dbo.sql_backup_history', 'backup_set_id') IS NULL
    ALTER TABLE [dbo].[sql_backup_history]
        ADD [backup_set_id] bigint NULL;
GO

SET QUOTED_IDENTIFIER ON;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [object_id] = OBJECT_ID(N'dbo.sql_backup_history') AND [name] = N'ux_sql_backup_history_set')
    CREATE UNIQUE INDEX [ux_sql_backup_history_set]
        ON [dbo].[sql_backup_history]([sql_server_id], [backup_set_id])
        WHERE [backup_set_id] IS NOT NULL;
GO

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

        INSERT INTO [dbo].[sql_backup_history]
            ([sql_server_id],[database_name],[backup_set_id],[backup_start],[backup_finish],[duration_minutes],[type],[backup_size],[compressed_size])
        SELECT @sql_server_id,[database_name],[backup_set_id],[backup_start],[backup_finish],[duration_minutes],[type],[backup_size],[compressed_size]
        FROM @backups;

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
GO

-- 8. sql_backup_history 自然唯一键（R4：同一次备份只一行；已有重复数据时建索引失败则提示清理）
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ux_sql_backup_history_natural' AND object_id = OBJECT_ID(N'dbo.sql_backup_history'))
BEGIN
    BEGIN TRY
        CREATE UNIQUE INDEX [ux_sql_backup_history_natural]
            ON [dbo].[sql_backup_history] ([sql_server_id], [database_name], [backup_finish], [type], [backup_size]);
    END TRY
    BEGIN CATCH
        PRINT N'WARNING: sql_backup_history 存在重复行，唯一索引未创建。请先清理重复（按 sql_server_id/database_name/backup_finish/type/backup_size 保留最小 id）后重跑本脚本。';
    END CATCH
END
GO
GO
