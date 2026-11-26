-- ============================================================
-- 升级脚本：archive_job 增加 Agent 进度上报列（幂等，可重复执行）
-- 对应实体：Monitoring.Infrastructure.Entities.ArchiveJob
--   BytesProcessed / ProgressNote / LastProgressAt
-- 用法：在 SharePointMonitoring 库执行本脚本
-- ============================================================

IF COL_LENGTH('archive_job', 'bytes_processed') IS NULL
    ALTER TABLE [archive_job] ADD [bytes_processed] bigint NOT NULL CONSTRAINT [df_archive_job_bytes_processed] DEFAULT 0;
GO

IF COL_LENGTH('archive_job', 'progress_note') IS NULL
    ALTER TABLE [archive_job] ADD [progress_note] nvarchar(500) NULL;
GO

IF COL_LENGTH('archive_job', 'last_progress_at') IS NULL
    ALTER TABLE [archive_job] ADD [last_progress_at] datetime2 NULL;
GO
