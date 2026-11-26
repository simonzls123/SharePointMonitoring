-- ============================================================
-- 升级脚本 42：归档存储设置新增「只读打开入口 URL」覆盖项（2026-09-22）
--   archive_storage_setting.open_url_base：页面可编辑的 Archive:OpenUrlBase 覆盖值，
--   归档写占位时用它拼 OpenUrl（Office 协议链接 / 只读代理入口），随新任务即时生效。
--   取值为空 = 不覆盖，回落到 appsettings 的 Archive:OpenUrlBase。
-- 用法：在 SharePointMonitoring 库执行。幂等，可重复执行。
-- ============================================================

IF COL_LENGTH('dbo.archive_storage_setting', 'open_url_base') IS NULL
BEGIN
    ALTER TABLE [dbo].[archive_storage_setting] ADD [open_url_base] nvarchar(500) NULL;
END
GO
