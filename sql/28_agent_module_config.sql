-- =============================================================
-- 28_agent_module_config.sql
-- R1：模块三态配置 + 运行状态 + 节点配置版本（总 PRD v2 第 9 章）
-- 幂等可重跑；只增不改。
-- =============================================================
SET XACT_ABORT ON;
GO

-- 1. 中心期望配置（Web 三态；无记录等价于 Inherit）
IF OBJECT_ID('dbo.agent_module_desired_config') IS NULL
BEGIN
    CREATE TABLE [dbo].[agent_module_desired_config] (
        [id]                 bigint IDENTITY NOT NULL,
        [server_node_id]     bigint        NOT NULL,
        [module_key]         nvarchar(50)  NOT NULL,
        [remote_override_mode] nvarchar(20) NOT NULL,   -- Inherit / Enabled / Disabled
        [settings_json]      nvarchar(max) NULL,        -- 仅白名单非敏感参数，不下发连接串/Token/路径
        [config_version]     bigint        NOT NULL,
        [updated_by]         nvarchar(200) NOT NULL,
        [updated_at]         datetime2     NOT NULL,
        [reason]             nvarchar(500) NOT NULL,
        CONSTRAINT [pk_agent_module_desired_config] PRIMARY KEY ([id]),
        CONSTRAINT [uq_agent_module_desired_config] UNIQUE ([server_node_id], [module_key]),
        CONSTRAINT [ck_agent_module_desired_mode] CHECK ([remote_override_mode] IN (N'Inherit', N'Enabled', N'Disabled'))
    );
    CREATE INDEX [ix_agent_module_desired_node] ON [dbo].[agent_module_desired_config] ([server_node_id], [config_version]);
END
GO

-- 2. Agent 回报的实际运行状态（只保留最新一行，历史趋势入健康历史表）
IF OBJECT_ID('dbo.agent_module_runtime_status') IS NULL
BEGIN
    CREATE TABLE [dbo].[agent_module_runtime_status] (
        [id]                    bigint IDENTITY NOT NULL,
        [server_node_id]        bigint        NOT NULL,
        [module_key]            nvarchar(50)  NOT NULL,
        [local_enabled]         bit           NOT NULL,
        [remote_override_mode]  nvarchar(20)  NOT NULL,
        [effective_enabled]     bit           NOT NULL,
        [config_source]         nvarchar(20)  NOT NULL,  -- Local / Web / LocalLocked / LocalControlOnly
        [runtime_state]         nvarchar(30)  NOT NULL,  -- Disabled/Starting/Running/Blocked/PermissionDenied/NotApplicable/Degraded/Failed
        [applied_config_version] bigint       NULL,
        [last_attempt_utc]      datetime2     NULL,
        [last_success_utc]      datetime2     NULL,
        [last_error_code]       nvarchar(50)  NULL,
        [last_error_message]    nvarchar(500) NULL,
        [duration_ms]           bigint        NULL,
        [row_count]             bigint        NULL,
        [backlog_bytes]         bigint        NULL,
        [backlog_records]       bigint        NULL,
        [cursor_lag_seconds]    bigint        NULL,
        [consecutive_failures]  int           NOT NULL CONSTRAINT [df_agent_module_runtime_failures] DEFAULT (0),
        [updated_at]            datetime2     NOT NULL,
        CONSTRAINT [pk_agent_module_runtime_status] PRIMARY KEY ([id]),
        CONSTRAINT [uq_agent_module_runtime_status] UNIQUE ([server_node_id], [module_key])
    );
    CREATE INDEX [ix_agent_module_runtime_node] ON [dbo].[agent_module_runtime_status] ([server_node_id]);
END
GO

-- 3. server_node 增加配置版本字段（一次 Web 事务原子更新：模块行 + 版本 + 审计）
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.server_node') AND name = N'desired_config_version')
    ALTER TABLE [dbo].[server_node] ADD [desired_config_version] bigint NOT NULL CONSTRAINT [df_server_node_desired_cfg] DEFAULT (0);
GO
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.server_node') AND name = N'applied_config_version')
    ALTER TABLE [dbo].[server_node] ADD [applied_config_version] bigint NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.server_node') AND name = N'last_config_updated_at')
    ALTER TABLE [dbo].[server_node] ADD [last_config_updated_at] datetime2 NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.server_node') AND name = N'last_config_applied_at')
    ALTER TABLE [dbo].[server_node] ADD [last_config_applied_at] datetime2 NULL;
GO

-- 4. audit_log 查询索引（配置审计复用现有表，不新建审计表）
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'ix_audit_log_object' AND object_id = OBJECT_ID(N'dbo.audit_log'))
    CREATE INDEX [ix_audit_log_object] ON [dbo].[audit_log] ([object_type], [object_id], [created_at]);
GO

-- 5. Agent 心跳上报模块运行状态：upsert 辅助存储过程（幂等，单行 per 节点+模块）
IF OBJECT_ID('dbo.usp_upsert_agent_module_runtime') IS NULL
EXEC(N'
CREATE PROCEDURE [dbo].[usp_upsert_agent_module_runtime]
    @serverNodeId bigint, @moduleKey nvarchar(50),
    @localEnabled bit, @remoteOverrideMode nvarchar(20), @effectiveEnabled bit,
    @configSource nvarchar(20), @runtimeState nvarchar(30), @appliedConfigVersion bigint,
    @lastAttemptUtc datetime2, @lastSuccessUtc datetime2, @lastErrorCode nvarchar(50),
    @lastErrorMessage nvarchar(500), @durationMs bigint, @rowCount bigint,
    @backlogBytes bigint, @backlogRecords bigint, @cursorLagSeconds bigint,
    @consecutiveFailures int
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE [dbo].[agent_module_runtime_status] WITH (UPDLOCK, HOLDLOCK)
       SET [local_enabled]=@localEnabled, [remote_override_mode]=@remoteOverrideMode,
           [effective_enabled]=@effectiveEnabled, [config_source]=@configSource,
           [runtime_state]=@runtimeState, [applied_config_version]=@appliedConfigVersion,
           [last_attempt_utc]=@lastAttemptUtc, [last_success_utc]=@lastSuccessUtc,
           [last_error_code]=@lastErrorCode, [last_error_message]=@lastErrorMessage,
           [duration_ms]=@durationMs, [row_count]=@rowCount,
           [backlog_bytes]=@backlogBytes, [backlog_records]=@backlogRecords,
           [cursor_lag_seconds]=@cursorLagSeconds, [consecutive_failures]=@consecutiveFailures,
           [updated_at]=SYSUTCDATETIME()
     WHERE [server_node_id]=@serverNodeId AND [module_key]=@moduleKey;
    IF @@ROWCOUNT = 0
        INSERT INTO [dbo].[agent_module_runtime_status]
            ([server_node_id],[module_key],[local_enabled],[remote_override_mode],[effective_enabled],
             [config_source],[runtime_state],[applied_config_version],[last_attempt_utc],[last_success_utc],
             [last_error_code],[last_error_message],[duration_ms],[row_count],[backlog_bytes],[backlog_records],
             [cursor_lag_seconds],[consecutive_failures],[updated_at])
        VALUES
            (@serverNodeId,@moduleKey,@localEnabled,@remoteOverrideMode,@effectiveEnabled,
             @configSource,@runtimeState,@appliedConfigVersion,@lastAttemptUtc,@lastSuccessUtc,
             @lastErrorCode,@lastErrorMessage,@durationMs,@rowCount,@backlogBytes,@backlogRecords,
             @cursorLagSeconds,@consecutiveFailures,SYSUTCDATETIME());
END');
GO

-- =============================================================
-- R4（总 PRD v2 第 12 章）：DatabaseCapacity/LogUsage 数据面 + backup 唯一键
-- =============================================================

-- 6. 数据库日志使用率表（SQL_LOG_USAGE 数据源；tempdb 表不可替代）
IF OBJECT_ID('dbo.sql_database_log_1min') IS NULL
BEGIN
    CREATE TABLE [dbo].[sql_database_log_1min] (
        [id]              bigint IDENTITY NOT NULL,
        [collect_time]    datetime2 NOT NULL,
        [sql_server_id]   bigint    NOT NULL,
        [database_name]   nvarchar(200) NOT NULL,
        [log_size_bytes]  bigint    NOT NULL,
        [log_used_bytes]  bigint    NOT NULL,
        [log_used_percent] decimal(9,2) NOT NULL,
        CONSTRAINT [pk_sql_database_log_1min] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_sql_database_log_time] ON [dbo].[sql_database_log_1min] ([collect_time], [sql_server_id], [database_name]);
END
GO

IF TYPE_ID(N'ingest.SqlDatabaseLogV1') IS NULL
EXEC(N'
CREATE TYPE [ingest].[SqlDatabaseLogV1] AS TABLE (
    [collect_time]    datetime2 NOT NULL,
    [database_name]   nvarchar(200) NOT NULL,
    [log_size_bytes]  bigint NOT NULL,
    [log_used_bytes]  bigint NOT NULL,
    [log_used_percent] decimal(9,2) NOT NULL
)');
GO

-- 7. 重建入库 SP：新增 @database_logs 分支（CREATE OR ALTER 幂等）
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
