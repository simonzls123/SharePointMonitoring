-- ============================================================
-- 升级脚本：SQL 深度诊断表（幂等，可重复执行）
-- 对应实体：SqlTopQuery / SqlIndexHealth / SqlAgReplica
-- 用法：在 SharePointMonitoring 库执行本脚本
-- ============================================================

IF OBJECT_ID('sql_top_query', 'U') IS NULL
BEGIN
    CREATE TABLE [sql_top_query] (
        [id] bigint NOT NULL IDENTITY,
        [collect_time] datetime2 NOT NULL,
        [sql_server_id] bigint NOT NULL,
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
        [query_plan_xml] nvarchar(max) NULL,
        CONSTRAINT [pk_sql_top_query] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_sql_top_query_time] ON [sql_top_query] ([collect_time], [sql_server_id], [query_hash]);
END
GO

IF OBJECT_ID('sql_index_health', 'U') IS NULL
BEGIN
    CREATE TABLE [sql_index_health] (
        [id] bigint NOT NULL IDENTITY,
        [collect_time] datetime2 NOT NULL,
        [sql_server_id] bigint NOT NULL,
        [database_name] nvarchar(200) NULL,
        [kind] nvarchar(30) NOT NULL,
        [object_name] nvarchar(400) NULL,
        [index_name] nvarchar(400) NULL,
        [metric] decimal(18,2) NOT NULL,
        [detail] nvarchar(max) NULL,
        CONSTRAINT [pk_sql_index_health] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_sql_index_health_time] ON [sql_index_health] ([collect_time], [sql_server_id], [kind]);
END
GO

IF OBJECT_ID('sql_ag_replica', 'U') IS NULL
BEGIN
    CREATE TABLE [sql_ag_replica] (
        [id] bigint NOT NULL IDENTITY,
        [collect_time] datetime2 NOT NULL,
        [sql_server_id] bigint NOT NULL,
        [ag_name] nvarchar(200) NULL,
        [replica_server] nvarchar(200) NULL,
        [database_name] nvarchar(200) NULL,
        [role] nvarchar(50) NULL,
        [synchronization_state] nvarchar(50) NULL,
        [synchronization_health] nvarchar(50) NULL,
        [send_queue_kb] bigint NOT NULL,
        [redo_queue_kb] bigint NOT NULL,
        [estimated_data_loss_seconds] int NULL,
        CONSTRAINT [pk_sql_ag_replica] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_sql_ag_replica_time] ON [sql_ag_replica] ([collect_time], [sql_server_id]);
END
GO
