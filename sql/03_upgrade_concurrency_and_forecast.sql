-- ============================================================
-- 升级脚本：归档任务并发令牌 + Content DB 到顶天数（幂等，可重复执行）
-- 对应实体改动：
--   ArchiveJob.ClaimVersion（乐观并发，防双领取）
--   ContentDbDailySnapshot.DaysToRedThreshold（预计 N 天触 200GB 红线）
-- 用法：在 SharePointMonitoring 库执行本脚本
-- ============================================================

IF COL_LENGTH('archive_job', 'claim_version') IS NULL
    ALTER TABLE [archive_job] ADD [claim_version] int NOT NULL CONSTRAINT [df_archive_job_claim_version] DEFAULT 0;
GO

IF COL_LENGTH('content_db_daily_snapshot', 'days_to_red_threshold') IS NULL
    ALTER TABLE [content_db_daily_snapshot] ADD [days_to_red_threshold] int NULL;
GO
