-- ============================================================
-- 升级脚本 36：FastScan 候选表（PRD v3 R4/R5）
-- 内容：archive_scan_item —— 内容库直读发现结果，与 archive_item 分离；
--       只有 SOM 复核 Verified 才建 archive_item/archive_job（复核闸门）。
-- 用法：在 SharePointMonitoring 库执行。幂等，可重复执行。
-- ============================================================

IF OBJECT_ID('archive_scan_item', 'U') IS NULL
BEGIN
    CREATE TABLE [archive_scan_item] (
        [id]            bigint IDENTITY(1,1) NOT NULL,
        [run_id]        uniqueidentifier NOT NULL,
        [policy_id]     bigint           NOT NULL,
        [site_url]      nvarchar(500)    NOT NULL,
        [web_id]        uniqueidentifier NULL,
        [list_id]       uniqueidentifier NULL,
        [dir_name]      nvarchar(2000)   NULL,
        [leaf_name]     nvarchar(260)    NOT NULL,
        [full_url_norm] nvarchar(2000)   NOT NULL,
        [file_length]   bigint           NOT NULL,
        [modified_utc]  datetime2        NULL,
        [created_utc]   datetime2        NULL,
        [hit_reason]    nvarchar(500)    NULL,
        [review_status] nvarchar(30)     NOT NULL CONSTRAINT [df_archive_scan_item_status] DEFAULT (N'Pending'),
        [review_error]  nvarchar(500)    NULL,
        [created_at]    datetime2        NOT NULL,
        CONSTRAINT [pk_archive_scan_item] PRIMARY KEY ([id])
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_archive_scan_item_run_url' AND object_id = OBJECT_ID('archive_scan_item'))
BEGIN
    CREATE UNIQUE INDEX [ux_archive_scan_item_run_url] ON [archive_scan_item] ([run_id], [full_url_norm]);
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_archive_scan_item_status' AND object_id = OBJECT_ID('archive_scan_item'))
BEGIN
    CREATE INDEX [ix_archive_scan_item_status] ON [archive_scan_item] ([policy_id], [review_status]);
END
GO
