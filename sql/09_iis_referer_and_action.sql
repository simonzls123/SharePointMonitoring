-- ============================================================
-- 升级脚本：IIS 明细增加 referer 与 action 列（幂等）
-- referer = cs(Referer) 来源页；action = 识别出的用户动作(Download/Upload/Delete/Search/PageView...)
-- 对应实体：IisRequestRaw.Referer / Action
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF COL_LENGTH('iis_request_raw', 'referer') IS NULL
    ALTER TABLE [iis_request_raw] ADD [referer] nvarchar(2000) NULL;
GO
IF COL_LENGTH('iis_request_raw', 'action') IS NULL
    ALTER TABLE [iis_request_raw] ADD [action] nvarchar(30) NULL;
GO

-- 便于"谁做了什么动作"查询的索引
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_iis_request_raw_user_action' AND object_id = OBJECT_ID('iis_request_raw'))
    CREATE INDEX [ix_iis_request_raw_user_action] ON [iis_request_raw] ([request_time], [username], [action]);
GO
