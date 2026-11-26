-- ============================================================
-- 升级脚本：归档企业能力（保留到期 / 法务保全 / 去重）（幂等）
-- 对应实体改动：
--   ArchivePolicy.RetentionDays / DispositionAction
--   ArchiveItem.ExpireAt / LegalHoldUntil / IsDeduplicated
--   ArchiveContentRef（archive_content_ref，单实例内容索引）
-- 用法：在 SharePointMonitoring 库执行本脚本
-- ============================================================

IF COL_LENGTH('archive_policy', 'retention_days') IS NULL
    ALTER TABLE [archive_policy] ADD [retention_days] int NULL;
GO
IF COL_LENGTH('archive_policy', 'disposition_action') IS NULL
    ALTER TABLE [archive_policy] ADD [disposition_action] nvarchar(30) NULL;
GO

IF COL_LENGTH('archive_item', 'expire_at') IS NULL
    ALTER TABLE [archive_item] ADD [expire_at] datetime2 NULL;
GO
IF COL_LENGTH('archive_item', 'legal_hold_until') IS NULL
    ALTER TABLE [archive_item] ADD [legal_hold_until] datetime2 NULL;
GO
IF COL_LENGTH('archive_item', 'is_deduplicated') IS NULL
    ALTER TABLE [archive_item] ADD [is_deduplicated] bit NOT NULL CONSTRAINT [df_archive_item_is_deduplicated] DEFAULT 0;
GO

IF OBJECT_ID('archive_content_ref', 'U') IS NULL
BEGIN
    CREATE TABLE [archive_content_ref] (
        [sha256] nvarchar(64) NOT NULL,
        [canonical_archive_id] nvarchar(64) NOT NULL,
        [canonical_storage_path] nvarchar(1000) NULL,
        [file_length] bigint NOT NULL,
        [ref_count] int NOT NULL,
        [first_seen_at] datetime2 NOT NULL,
        [last_seen_at] datetime2 NOT NULL,
        CONSTRAINT [pk_archive_content_ref] PRIMARY KEY ([sha256])
    );
END
GO
