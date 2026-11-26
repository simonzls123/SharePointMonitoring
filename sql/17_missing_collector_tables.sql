-- ============================================================
-- 升级脚本：补齐 Monitoring.Agent 完整采集缺失的 4 张表（幂等）
-- 真实环境(2026-06-14)测试发现：生产库缺 event_log_raw / uls_log_raw / app_pool_status / windows_service_status，
-- 启用 PerfCounter 之外的事件日志/ULS/应用池/服务状态采集时中心 ingest 报「对象名无效」→ 500。
-- 这些实体在 SQLite(EnsureCreated) 自动建、SQL Server 需手写脚本。列名 snake_case 对齐实体。
-- 说明：event_log_raw/uls_log_raw 的 line_key 建【普通】索引而非唯一——这两类采集中心侧未做记录级去重，
--       若设唯一索引、agent 重发会触发与 IIS 同样的「整批 500/毒 spool」（见 sql/16 与 DedupIisAsync 修复历史）。
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF OBJECT_ID('event_log_raw','U') IS NULL
BEGIN
    CREATE TABLE [event_log_raw] (
        [id] bigint NOT NULL IDENTITY,
        [server_id] bigint NOT NULL,
        [time_created] datetime2 NOT NULL,
        [log_name] nvarchar(100) NOT NULL,
        [event_id] int NOT NULL,
        [provider] nvarchar(200) NULL,
        [level] tinyint NOT NULL,
        [machine_name] nvarchar(200) NULL,
        [message] nvarchar(max) NULL,
        [correlation_activity_id] nvarchar(64) NULL,
        [line_key] nvarchar(200) NOT NULL,
        CONSTRAINT [pk_event_log_raw] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_event_log_raw_time] ON [event_log_raw] ([time_created]);
    CREATE INDEX [ix_event_log_raw_line_key] ON [event_log_raw] ([line_key]);
END
GO

IF OBJECT_ID('uls_log_raw','U') IS NULL
BEGIN
    CREATE TABLE [uls_log_raw] (
        [id] bigint NOT NULL IDENTITY,
        [server_id] bigint NOT NULL,
        [timestamp] datetime2 NOT NULL,
        [process] nvarchar(200) NULL,
        [product] nvarchar(200) NULL,
        [category] nvarchar(200) NULL,
        [level] nvarchar(30) NULL,
        [correlation_id] nvarchar(64) NULL,
        [message] nvarchar(max) NULL,
        [server_name] nvarchar(100) NULL,
        [occurrence_count] int NOT NULL,
        [line_key] nvarchar(200) NOT NULL,
        CONSTRAINT [pk_uls_log_raw] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_uls_log_raw_time] ON [uls_log_raw] ([timestamp]);
    CREATE INDEX [ix_uls_log_raw_line_key] ON [uls_log_raw] ([line_key]);
END
GO

IF OBJECT_ID('app_pool_status','U') IS NULL
BEGIN
    CREATE TABLE [app_pool_status] (
        [id] bigint NOT NULL IDENTITY,
        [server_id] bigint NOT NULL,
        [collect_time] datetime2 NOT NULL,
        [name] nvarchar(200) NOT NULL,
        [state] nvarchar(30) NOT NULL,
        [process_id] int NULL,
        [last_recycle_utc] datetime2 NULL,
        [unplanned_recycle_count24h] int NOT NULL,
        CONSTRAINT [pk_app_pool_status] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_app_pool_status_time] ON [app_pool_status] ([collect_time]);
END
GO

IF OBJECT_ID('windows_service_status','U') IS NULL
BEGIN
    CREATE TABLE [windows_service_status] (
        [id] bigint NOT NULL IDENTITY,
        [server_id] bigint NOT NULL,
        [collect_time] datetime2 NOT NULL,
        [service_name] nvarchar(200) NOT NULL,
        [display_name] nvarchar(300) NULL,
        [status] nvarchar(30) NOT NULL,
        CONSTRAINT [pk_windows_service_status] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_windows_service_status_time] ON [windows_service_status] ([collect_time]);
END
GO
