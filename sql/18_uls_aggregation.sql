-- ============================================================
-- 升级脚本 18：ULS 诊断日志降采样汇总表 + 收敛 line_key 唯一索引（幂等）
-- 背景(2026-06-14 真实环境)：ULS 原始行海量（Medium 占 91.9%、High 占 3.9%），逐条原样入库
-- 与 SharePoint 内容库共享实例(192.0.2.6)，有事务日志/TempDB/锁争用风险。
-- 方案：① 加 uls_log_summary（5 分钟桶 × server × Area × Category × Level 聚合），趋势/看板查汇总；
--       ② line_key 唯一索引降级为普通索引——中心已用 DedupUlsAsync 做记录级去重，
--          若保留唯一索引，agent 重发/spool 补传撞约束会使整批 INSERT 失败(500)→毒批永久重试。
-- 说明：uls_log_summary 实体在 SQLite(EnsureCreated) 自动建、SQL Server 走本脚本；列名 snake_case 对齐实体。
--       本脚本仅对 SQL Server 生效（SchemaMigrator 有 IsSqlServer 守卫）。
-- 用法：在 SharePointMonitoring 库执行（或经 SchemaMigrator 自动应用）
-- ============================================================

IF OBJECT_ID('uls_log_summary','U') IS NULL
BEGIN
    CREATE TABLE [uls_log_summary] (
        [id] bigint NOT NULL IDENTITY,
        [bucket_start] datetime2 NOT NULL,
        [server_id] bigint NOT NULL,
        [server_name] nvarchar(100) NULL,
        [product] nvarchar(200) NULL,
        [category] nvarchar(200) NULL,
        [level] nvarchar(30) NOT NULL,
        [event_count] bigint NOT NULL,
        [distinct_correlation_count] int NOT NULL,
        [sample_message] nvarchar(4000) NULL,
        [sample_correlation_id] nvarchar(64) NULL,
        [first_seen_utc] datetime2 NOT NULL,
        [last_seen_utc] datetime2 NOT NULL,
        CONSTRAINT [pk_uls_log_summary] PRIMARY KEY ([id])
    );
    CREATE INDEX [ix_uls_log_summary_b] ON [uls_log_summary] ([bucket_start],[server_id],[level]);
    CREATE INDEX [ix_uls_log_summary_pc] ON [uls_log_summary] ([bucket_start],[product],[category]);
END
GO

-- 降级 uls_log_raw 的 line_key 唯一索引为普通索引（消毒批根因，幂等）。
-- 按【列】动态定位唯一索引名，兼容 sql/01 的 ix_uls_log_raw_line_key(UNIQUE) 与 EF 约定名 IX_uls_log_raw_LineKey 两种来源。
-- 在已应用 sql/17（line_key 本就是普通索引）的库上此段为 no-op。
DECLARE @ulsIx sysname;
SELECT @ulsIx = i.name
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE i.object_id = OBJECT_ID('uls_log_raw') AND i.is_unique = 1 AND c.name = 'line_key';
IF @ulsIx IS NOT NULL
    EXEC('DROP INDEX [' + @ulsIx + '] ON [uls_log_raw]');
IF OBJECT_ID('uls_log_raw','U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('uls_log_raw') AND name = 'ix_uls_log_raw_line_key')
    CREATE INDEX [ix_uls_log_raw_line_key] ON [uls_log_raw] ([line_key]);
GO

-- 同理降级 event_log_raw 的 line_key 唯一索引（同款毒批风险）。
DECLARE @evtIx sysname;
SELECT @evtIx = i.name
FROM sys.indexes i
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE i.object_id = OBJECT_ID('event_log_raw') AND i.is_unique = 1 AND c.name = 'line_key';
IF @evtIx IS NOT NULL
    EXEC('DROP INDEX [' + @evtIx + '] ON [event_log_raw]');
IF OBJECT_ID('event_log_raw','U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('event_log_raw') AND name = 'ix_event_log_raw_line_key')
    CREATE INDEX [ix_event_log_raw_line_key] ON [event_log_raw] ([line_key]);
GO
