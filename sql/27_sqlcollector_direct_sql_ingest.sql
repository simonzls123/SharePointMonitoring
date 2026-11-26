-- ============================================================================
-- Upgrade 27: Monitoring.SqlCollector direct SQL ingestion (no API / no EF)
--
-- Read plane (monitored instance): VIEW SERVER STATE; database-scoped queries
-- are filtered with HAS_DBACCESS and inaccessible databases are skipped.
-- Write plane (Monitoring DB): encrypted TDS -> one TVP stored procedure call.
-- ORIGINAL_LOGIN() is bound to exactly one SQL server_node. The caller receives
-- procedure/TVP permissions only and never receives table DML permissions.
-- ============================================================================

IF SCHEMA_ID(N'ingest') IS NULL
    EXEC(N'CREATE SCHEMA [ingest] AUTHORIZATION [dbo]');
GO

IF OBJECT_ID(N'[dbo].[sql_collector_principal]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[sql_collector_principal]
    (
        [id] bigint IDENTITY(1,1) NOT NULL CONSTRAINT [pk_sql_collector_principal] PRIMARY KEY,
        [principal_name] nvarchar(256) NOT NULL,
        [collector_id] nvarchar(100) NOT NULL,
        [server_node_id] bigint NOT NULL,
        [enabled] bit NOT NULL CONSTRAINT [df_sql_collector_principal_enabled] DEFAULT (1),
        [created_at] datetime2 NOT NULL CONSTRAINT [df_sql_collector_principal_created_at] DEFAULT (SYSUTCDATETIME()),
        [updated_at] datetime2 NULL,
        CONSTRAINT [fk_sql_collector_principal_server_node]
            FOREIGN KEY ([server_node_id]) REFERENCES [dbo].[server_node]([id])
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [object_id] = OBJECT_ID(N'[dbo].[sql_collector_principal]') AND [name] = N'ux_sql_collector_principal_name')
    CREATE UNIQUE INDEX [ux_sql_collector_principal_name] ON [dbo].[sql_collector_principal]([principal_name]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [object_id] = OBJECT_ID(N'[dbo].[sql_collector_principal]') AND [name] = N'ux_sql_collector_principal_collector_id')
    CREATE UNIQUE INDEX [ux_sql_collector_principal_collector_id] ON [dbo].[sql_collector_principal]([collector_id]);
GO

IF TYPE_ID(N'ingest.SqlConnectionV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlConnectionV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [database_name] nvarchar(200) NULL,
    [host_name] nvarchar(200) NULL,
    [login_name] nvarchar(200) NULL,
    [program_name] nvarchar(400) NULL,
    [status] nvarchar(50) NULL,
    [connection_count] int NOT NULL
)');
GO

IF TYPE_ID(N'ingest.SqlRequestV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlRequestV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [database_name] nvarchar(200) NULL,
    [active_requests] int NOT NULL,
    [blocked_sessions] int NOT NULL,
    [max_blocking_seconds] int NOT NULL,
    [total_cpu_ms] bigint NOT NULL,
    [total_elapsed_ms] bigint NOT NULL,
    [total_reads] bigint NOT NULL,
    [total_writes] bigint NOT NULL
)');
GO

IF TYPE_ID(N'ingest.SqlWaitV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlWaitV1] AS TABLE
(
    [bucket_start] datetime2 NOT NULL,
    [wait_type] nvarchar(120) NOT NULL,
    [waiting_tasks_delta] bigint NOT NULL,
    [wait_time_ms_delta] bigint NOT NULL,
    [signal_wait_time_ms_delta] bigint NOT NULL
)');
GO

IF TYPE_ID(N'ingest.SqlFileIoV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlFileIoV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [database_name] nvarchar(200) NULL,
    [file_type] nvarchar(20) NOT NULL,
    [physical_name] nvarchar(1000) NULL,
    [read_latency_ms] decimal(10,2) NOT NULL,
    [write_latency_ms] decimal(10,2) NOT NULL,
    [size_on_disk_bytes] bigint NOT NULL
)');
GO

IF TYPE_ID(N'ingest.SqlDeadlockV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlDeadlockV1] AS TABLE
(
    [event_time] datetime2 NOT NULL,
    [database_name] nvarchar(200) NULL,
    [victim_process] int NOT NULL,
    [application] nvarchar(400) NULL,
    [host_name] nvarchar(200) NULL,
    [input_buffer] nvarchar(max) NULL
)');
GO

IF TYPE_ID(N'ingest.SqlTempDbV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlTempDbV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [total_size_bytes] bigint NOT NULL,
    [used_bytes] bigint NOT NULL,
    [version_store_bytes] bigint NOT NULL,
    [user_objects_bytes] bigint NOT NULL,
    [internal_objects_bytes] bigint NOT NULL,
    [used_percent] decimal(10,2) NOT NULL
)');
GO

IF TYPE_ID(N'ingest.SqlBackupV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlBackupV1] AS TABLE
(
    [database_name] nvarchar(200) NOT NULL,
    [backup_start] datetime2 NOT NULL,
    [backup_finish] datetime2 NOT NULL,
    [duration_minutes] int NOT NULL,
    [type] nvarchar(20) NOT NULL,
    [backup_size] bigint NOT NULL,
    [compressed_size] bigint NULL
)');
GO

IF TYPE_ID(N'ingest.SqlTopQueryV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlTopQueryV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [query_hash] nvarchar(64) NOT NULL,
    [database_name] nvarchar(200) NULL,
    [execution_count] bigint NOT NULL,
    [total_worker_time_ms] bigint NOT NULL,
    [total_elapsed_time_ms] bigint NOT NULL,
    [total_logical_reads] bigint NOT NULL,
    [total_logical_writes] bigint NOT NULL,
    [avg_worker_time_ms] bigint NOT NULL,
    [avg_elapsed_time_ms] bigint NOT NULL,
    [sql_text] nvarchar(max) NULL,
    [query_plan_xml] nvarchar(max) NULL
)');
GO

IF TYPE_ID(N'ingest.SqlIndexHealthV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlIndexHealthV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [database_name] nvarchar(200) NULL,
    [kind] nvarchar(30) NOT NULL,
    [object_name] nvarchar(400) NULL,
    [index_name] nvarchar(400) NULL,
    [metric] decimal(18,2) NOT NULL,
    [detail] nvarchar(max) NULL
)');
GO

IF TYPE_ID(N'ingest.SqlAgReplicaV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[SqlAgReplicaV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [ag_name] nvarchar(200) NULL,
    [replica_server] nvarchar(200) NULL,
    [database_name] nvarchar(200) NULL,
    [role] nvarchar(50) NULL,
    [synchronization_state] nvarchar(50) NULL,
    [synchronization_health] nvarchar(50) NULL,
    [send_queue_kb] bigint NOT NULL,
    [redo_queue_kb] bigint NOT NULL,
    [estimated_data_loss_seconds] int NULL
)');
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
    @ag_replicas [ingest].[SqlAgReplicaV1] READONLY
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
        + (SELECT COUNT_BIG(*) FROM @ag_replicas);

    IF @record_count_big < 1 OR @record_count_big > 100000
        THROW 51171, N'单批记录数必须在 1 到 100000 之间', 1;
    IF EXISTS (SELECT 1 FROM @connections WHERE [connection_count] < 0)
       OR EXISTS (SELECT 1 FROM @requests WHERE [active_requests] < 0 OR [blocked_sessions] < 0)
       OR EXISTS (SELECT 1 FROM @file_io WHERE [size_on_disk_bytes] < 0)
       OR EXISTS (SELECT 1 FROM @tempdb WHERE [total_size_bytes] < 0 OR [used_bytes] < 0)
       OR EXISTS (SELECT 1 FROM @backups WHERE [backup_size] < 0)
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
            ([sql_server_id],[database_name],[backup_start],[backup_finish],[duration_minutes],[type],[backup_size],[compressed_size])
        SELECT @sql_server_id,[database_name],[backup_start],[backup_finish],[duration_minutes],[type],[backup_size],[compressed_size]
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
