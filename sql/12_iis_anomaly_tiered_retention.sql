-- ============================================================
-- 升级脚本：IIS 明细异常标记 + 分级保留（幂等）
-- is_anomaly：慢/错误/敏感动作=1，正常请求=0。
-- 配合保留策略：正常行短留(默认6小时,聚合后即清)、异常行长留(默认30天可追溯)，砍长期堆积 ~90%。
-- 对应实体：IisRequestRaw.IsAnomaly
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF COL_LENGTH('iis_request_raw', 'is_anomaly') IS NULL
    ALTER TABLE [iis_request_raw] ADD [is_anomaly] bit NOT NULL CONSTRAINT [df_iis_request_raw_is_anomaly] DEFAULT 0;
GO

-- 支撑分级保留删除 WHERE is_anomaly=? AND request_time<?
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_iis_request_raw_anomaly_time' AND object_id = OBJECT_ID('iis_request_raw'))
    CREATE INDEX [ix_iis_request_raw_anomaly_time] ON [iis_request_raw] ([is_anomaly], [request_time]);
GO
