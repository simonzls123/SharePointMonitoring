-- ============================================================
-- 升级脚本：归档策略「自动归档」开关（幂等）
-- AutoArchive=1：命中候选后由后台定时任务自动「免审批 → 归档 → 删源」，零人工点击（含每轮限额护栏）。
-- 配套配置：Archive:AutoArchiveIntervalSeconds（默认 120）、Archive:AutoArchiveMaxFilesPerRun（默认 50）。
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF COL_LENGTH('archive_policy', 'auto_archive') IS NULL
BEGIN
    ALTER TABLE [archive_policy] ADD [auto_archive] bit NOT NULL CONSTRAINT [df_archive_policy_auto_archive] DEFAULT (0);
END
GO
