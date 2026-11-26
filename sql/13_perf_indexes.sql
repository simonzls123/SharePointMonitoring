-- ============================================================
-- 升级脚本：性能优化索引（幂等）
-- 支撑 slow-requests 在时间窗内按耗时排序（避免命中时间范围后仍全窗口 Sort）。
-- 对应 DbContext 索引：IisRequestRaw (RequestTime, TimeTakenMs)
-- 用法：在 SharePointMonitoring 库执行
-- ============================================================

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_iis_request_raw_time_taken' AND object_id = OBJECT_ID('iis_request_raw'))
    CREATE INDEX [ix_iis_request_raw_time_taken] ON [iis_request_raw] ([request_time], [time_taken_ms]);
GO
