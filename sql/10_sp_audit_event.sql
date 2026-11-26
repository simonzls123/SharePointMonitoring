-- ============================================================
-- 升级脚本：SharePoint 用户操作审计表（幂等）
-- 对应实体：SpAuditEvent。数据来自 SPAuditQuery，经 Archive.Agent 上报 /api/ingest/batch (type=sp_audit)。
-- 与 audit_log（中心系统自身操作审计）刻意分离。
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF OBJECT_ID('sp_audit_event', 'U') IS NULL
BEGIN
    CREATE TABLE [sp_audit_event] (
        [id] bigint NOT NULL IDENTITY,
        [farm_id] nvarchar(100) NULL,
        [site_id] uniqueidentifier NOT NULL,
        [web_id] uniqueidentifier NULL,
        [list_id] uniqueidentifier NULL,
        [item_id] int NULL,
        [item_type] nvarchar(50) NULL,
        [event_type] nvarchar(50) NOT NULL,
        [action_category] nvarchar(50) NULL,
        [user_login] nvarchar(256) NULL,
        [doc_location] nvarchar(2000) NULL,
        [occurred_utc] datetime2 NOT NULL,
        [ingested_at] datetime2 NOT NULL,
        [event_data_xml] nvarchar(max) NULL,
        [dedup_key] nvarchar(64) NOT NULL,
        CONSTRAINT [pk_sp_audit_event] PRIMARY KEY ([id])
    );
    CREATE UNIQUE INDEX [ux_sp_audit_event_dedup] ON [sp_audit_event] ([dedup_key]);
    CREATE INDEX [ix_sp_audit_event_user] ON [sp_audit_event] ([occurred_utc], [user_login]);
    CREATE INDEX [ix_sp_audit_event_type] ON [sp_audit_event] ([occurred_utc], [event_type]);
    CREATE INDEX [ix_sp_audit_event_site] ON [sp_audit_event] ([site_id], [occurred_utc]);
END
GO
