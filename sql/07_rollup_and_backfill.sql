-- ============================================================
-- 升级脚本：多级 rollup 降采样 + 晚到数据回补（幂等）
-- 对应实体：RequestHourlySummary / RequestDailySummary / DirtyAggregationWindow / AggregationCheckpoint
-- 用法：在 SharePointMonitoring 库执行本脚本
-- ============================================================

IF OBJECT_ID('request_hourly_summary', 'U') IS NULL
BEGIN
    CREATE TABLE [request_hourly_summary] (
        [id] bigint NOT NULL IDENTITY,
        [bucket_start] datetime2 NOT NULL,
        [environment_id] bigint NULL,
        [server_id] bigint NOT NULL,
        [web_application_id] bigint NULL,
        [site_collection_id] bigint NULL,
        [request_type] nvarchar(50) NOT NULL,
        [request_count] bigint NOT NULL,
        [error4xx_count] bigint NOT NULL,
        [error5xx_count] bigint NOT NULL,
        [status503count] bigint NOT NULL,
        [avg_ms] decimal(10,2) NOT NULL,
        [p95ms] int NOT NULL,
        [p99ms] int NOT NULL,
        [max_ms] int NOT NULL,
        [bytes_sent] bigint NOT NULL,
        [unique_user_count] int NOT NULL,
        [percentile_quality] nvarchar(20) NOT NULL,
        CONSTRAINT [pk_request_hourly_summary] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_request_hourly_summary_b] ON [request_hourly_summary] ([bucket_start], [site_collection_id], [request_type]);
END
GO

IF OBJECT_ID('request_daily_summary', 'U') IS NULL
BEGIN
    CREATE TABLE [request_daily_summary] (
        [id] bigint NOT NULL IDENTITY,
        [bucket_start] datetime2 NOT NULL,
        [environment_id] bigint NULL,
        [server_id] bigint NOT NULL,
        [web_application_id] bigint NULL,
        [site_collection_id] bigint NULL,
        [request_type] nvarchar(50) NOT NULL,
        [request_count] bigint NOT NULL,
        [error4xx_count] bigint NOT NULL,
        [error5xx_count] bigint NOT NULL,
        [status503count] bigint NOT NULL,
        [avg_ms] decimal(10,2) NOT NULL,
        [p95ms] int NOT NULL,
        [p99ms] int NOT NULL,
        [max_ms] int NOT NULL,
        [bytes_sent] bigint NOT NULL,
        [unique_user_count] int NOT NULL,
        [percentile_quality] nvarchar(20) NOT NULL,
        CONSTRAINT [pk_request_daily_summary] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_request_daily_summary_b] ON [request_daily_summary] ([bucket_start], [site_collection_id], [request_type]);
END
GO

IF OBJECT_ID('dirty_aggregation_window', 'U') IS NULL
BEGIN
    CREATE TABLE [dirty_aggregation_window] (
        [id] bigint NOT NULL IDENTITY,
        [bucket_start] datetime2 NOT NULL,
        [marked_at] datetime2 NOT NULL,
        [processed] bit NOT NULL,
        CONSTRAINT [pk_dirty_aggregation_window] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_dirty_aggregation_window_p] ON [dirty_aggregation_window] ([processed], [bucket_start]);
END
GO

IF OBJECT_ID('aggregation_checkpoint', 'U') IS NULL
BEGIN
    CREATE TABLE [aggregation_checkpoint] (
        [id] int NOT NULL,
        [last_aggregated_bucket] datetime2 NOT NULL,
        [updated_at] datetime2 NOT NULL,
        CONSTRAINT [pk_aggregation_checkpoint] PRIMARY KEY ([id])
    );
END
GO
