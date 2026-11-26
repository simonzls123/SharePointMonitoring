-- ============================================================
-- 升级脚本：补齐 SQL 深度诊断中缺失的 3 张表（幂等）
-- 真实环境(2026-06-14)测试发现：生产库缺 sql_tempdb_1min / sql_deadlock_1min / sql_backup_history，
-- 导致 SqlCollector 上报 tempdb/死锁/备份指标时中心 ingest 报「对象名无效」→ HTTP 500、数据落 spool。
-- 这几张实体在 SQLite(EnsureCreated)自动建、但 SQL Server 需手写脚本。列名 snake_case 对齐实体。
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF OBJECT_ID('sql_tempdb_1min','U') IS NULL
BEGIN
    CREATE TABLE [sql_tempdb_1min] (
        [id] bigint NOT NULL IDENTITY,
        [collect_time] datetime2 NOT NULL,
        [sql_server_id] bigint NOT NULL,
        [total_size_bytes] bigint NOT NULL,
        [used_bytes] bigint NOT NULL,
        [version_store_bytes] bigint NOT NULL,
        [user_objects_bytes] bigint NOT NULL,
        [internal_objects_bytes] bigint NOT NULL,
        [used_percent] decimal(10,2) NOT NULL,
        CONSTRAINT [pk_sql_tempdb_1min] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_sql_tempdb_1min_time] ON [sql_tempdb_1min] ([collect_time]);
END
GO

IF OBJECT_ID('sql_deadlock_1min','U') IS NULL
BEGIN
    CREATE TABLE [sql_deadlock_1min] (
        [id] bigint NOT NULL IDENTITY,
        [event_time] datetime2 NOT NULL,
        [sql_server_id] bigint NOT NULL,
        [database_name] nvarchar(200) NULL,
        [victim_process] int NOT NULL,
        [application] nvarchar(400) NULL,
        [host_name] nvarchar(200) NULL,
        [input_buffer] nvarchar(max) NULL,
        CONSTRAINT [pk_sql_deadlock_1min] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_sql_deadlock_1min_time] ON [sql_deadlock_1min] ([event_time]);
END
GO

IF OBJECT_ID('sql_backup_history','U') IS NULL
BEGIN
    CREATE TABLE [sql_backup_history] (
        [id] bigint NOT NULL IDENTITY,
        [sql_server_id] bigint NOT NULL,
        [database_name] nvarchar(200) NOT NULL,
        [backup_start] datetime2 NOT NULL,
        [backup_finish] datetime2 NOT NULL,
        [duration_minutes] int NOT NULL,
        [type] nvarchar(20) NOT NULL,
        [backup_size] bigint NOT NULL,
        [compressed_size] bigint NULL,
        CONSTRAINT [pk_sql_backup_history] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_sql_backup_history_db] ON [sql_backup_history] ([database_name], [backup_start]);
END
GO
