-- ============================================================
-- 升级脚本 39：归档只读打开审计（PRD v3 R8/A20）
--   archive_open_audit：每次"打开归档内容/被拒绝写入"都留痕
-- 用法：在 SharePointMonitoring 库执行。幂等，可重复执行。
-- ============================================================

IF OBJECT_ID('archive_open_audit', 'U') IS NULL
BEGIN
    CREATE TABLE [archive_open_audit] (
        [id]           bigint IDENTITY(1,1) NOT NULL,
        [archive_id]   nvarchar(64)   NOT NULL,
        [actor]        nvarchar(200)  NULL,
        [client_ip]    nvarchar(64)   NULL,
        [method]       nvarchar(20)   NOT NULL,
        [result]       nvarchar(30)   NOT NULL,
        [user_agent]   nvarchar(500)  NULL,
        [occurred_utc] datetime2      NOT NULL,
        CONSTRAINT [pk_archive_open_audit] PRIMARY KEY ([id])
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_archive_open_audit_archive' AND object_id = OBJECT_ID('archive_open_audit'))
BEGIN
    CREATE INDEX [ix_archive_open_audit_archive] ON [archive_open_audit] ([archive_id], [occurred_utc] DESC);
END
GO
