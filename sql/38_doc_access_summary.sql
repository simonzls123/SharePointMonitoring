-- ============================================================
-- 升级脚本 38：访问热度（PRD v3 R3）
--   doc_access_summary   ：按文档的访问热度汇总（采集组件上报，中心侧用于访问条件判定）
--   access_collector_state：采集组件水位与可信起点（trustedSince —— 数据不足时禁止自动归档）
-- 用法：在 SharePointMonitoring 库执行。幂等，可重复执行。
-- ============================================================

IF OBJECT_ID('doc_access_summary', 'U') IS NULL
BEGIN
    CREATE TABLE [doc_access_summary] (
        [id]                bigint IDENTITY(1,1) NOT NULL,
        [site_url]          nvarchar(500)  NOT NULL,
        [doc_url_norm]      nvarchar(2000) NOT NULL,
        [last_access_utc]   datetime2      NULL,
        [last_view_utc]     datetime2      NULL,
        [last_write_utc]    datetime2      NULL,
        [access_count_30d]  int            NOT NULL CONSTRAINT [df_das_c30]  DEFAULT (0),
        [access_count_180d] int            NOT NULL CONSTRAINT [df_das_c180] DEFAULT (0),
        [access_count_365d] int            NOT NULL CONSTRAINT [df_das_c365] DEFAULT (0),
        [sources]           nvarchar(50)   NULL,
        [updated_at]        datetime2      NOT NULL,
        CONSTRAINT [pk_doc_access_summary] PRIMARY KEY ([id])
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_doc_access_summary_url' AND object_id = OBJECT_ID('doc_access_summary'))
BEGIN
    CREATE UNIQUE INDEX [ux_doc_access_summary_url] ON [doc_access_summary] ([doc_url_norm]);
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_doc_access_summary_last' AND object_id = OBJECT_ID('doc_access_summary'))
BEGIN
    CREATE INDEX [ix_doc_access_summary_last] ON [doc_access_summary] ([site_url], [last_access_utc]);
END
GO

IF OBJECT_ID('access_collector_state', 'U') IS NULL
BEGIN
    CREATE TABLE [access_collector_state] (
        [id]                bigint IDENTITY(1,1) NOT NULL,
        [collector_key]     nvarchar(400)  NOT NULL,
        [collector_id]      nvarchar(100)  NOT NULL,
        [site_url]          nvarchar(500)  NULL,
        [source]            nvarchar(20)   NOT NULL,
        [watermark_utc]     datetime2      NULL,
        [trusted_since_utc] datetime2      NULL,
        [last_ok_utc]       datetime2      NULL,
        [last_error]        nvarchar(1000) NULL,
        CONSTRAINT [pk_access_collector_state] PRIMARY KEY ([id])
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_access_collector_state_key' AND object_id = OBJECT_ID('access_collector_state'))
BEGIN
    CREATE UNIQUE INDEX [ux_access_collector_state_key] ON [access_collector_state] ([collector_key]);
END
GO
