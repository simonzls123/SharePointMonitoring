-- ============================================================
-- 升级脚本：View 访问热度聚合表（审计分级，幂等）
-- View(读) 不逐条存，按 (用户,文档,天) 聚合计数，既可追溯又控量（~万行/天 vs 逐条 ~GB/天）。
-- 对应实体：SpViewAccess。中心 ingest 按 group_key upsert 累加。
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF OBJECT_ID('sp_view_access', 'U') IS NULL
BEGIN
    CREATE TABLE [sp_view_access] (
        [id] bigint NOT NULL IDENTITY,
        [farm_id] nvarchar(100) NULL,
        [site_id] uniqueidentifier NOT NULL,
        [user_login] nvarchar(256) NULL,
        [doc_location] nvarchar(2000) NULL,
        [item_id] int NULL,
        [access_date] datetime2 NOT NULL,
        [access_count] bigint NOT NULL,
        [first_at_utc] datetime2 NOT NULL,
        [last_at_utc] datetime2 NOT NULL,
        [group_key] nvarchar(64) NOT NULL,
        CONSTRAINT [pk_sp_view_access] PRIMARY KEY ([id])
    );
    CREATE UNIQUE INDEX [ux_sp_view_access_group] ON [sp_view_access] ([group_key]);
    CREATE INDEX [ix_sp_view_access_doc] ON [sp_view_access] ([access_date], [doc_location]);
    CREATE INDEX [ix_sp_view_access_user] ON [sp_view_access] ([access_date], [user_login]);
END
GO
