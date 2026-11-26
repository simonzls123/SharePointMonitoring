-- ============================================================
-- 升级脚本 34：归档 Agent 多网站集多线程与心跳观测化（PRD V1.1）
-- 内容：
--   1. server_node.site_url：ARCHIVE Agent 绑定的网站集
--   2. archive_job.site_url / bytes_per_second：任务归属网站集 + 吞吐
--   3. archive_item.url_hash + 唯一索引：边扫描边归档幂等去重（同文件仅一条记录）
--   4. archive_agent_worker：worker 级心跳表（AgentId:SiteUrl:Slot，租约判死）
--   5. archive_scan_state：扫描水位/断点续扫（全量+增量）
--   6. claim/去重/监控查询覆盖索引（大库零回表）
-- 用法：在 SharePointMonitoring 库执行。全部幂等，可重复执行。
-- ============================================================

-- ---------- 1. server_node.site_url ----------
IF COL_LENGTH('server_node', 'site_url') IS NULL
BEGIN
    ALTER TABLE [server_node] ADD [site_url] nvarchar(1000) NULL;
END
GO

-- ---------- 2. archive_job.site_url / bytes_per_second ----------
IF COL_LENGTH('archive_job', 'site_url') IS NULL
BEGIN
    ALTER TABLE [archive_job] ADD [site_url] nvarchar(1000) NULL;
END
GO
IF COL_LENGTH('archive_job', 'bytes_per_second') IS NULL
BEGIN
    ALTER TABLE [archive_job] ADD [bytes_per_second] bigint NULL;
END
GO

-- 回填：存量任务的 site_url 从 archive_item 冗余过来
UPDATE j SET [site_url] = i.[site_url]
FROM [archive_job] j
JOIN [archive_item] i ON i.[archive_id] = j.[archive_id]
WHERE j.[site_url] IS NULL AND i.[site_url] IS NOT NULL;
GO

-- claim 覆盖索引（PRD R10）：过滤 + 排序 + 租约谓词零回表
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_archive_job_site_status' AND object_id = OBJECT_ID('archive_job'))
BEGIN
    CREATE INDEX [ix_archive_job_site_status] ON [archive_job] ([site_url], [status])
        INCLUDE ([priority], [lease_until], [lease_owner], [claim_version], [job_type], [archive_id], [bytes_processed]);
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_archive_job_status' AND object_id = OBJECT_ID('archive_job'))
BEGIN
    CREATE INDEX [ix_archive_job_status] ON [archive_job] ([status]) INCLUDE ([id]);
END
GO

-- ---------- 3. archive_item.url_hash 幂等键 ----------
-- url_hash = MD5(LOWER(site_url) + '|' + LOWER(original_url))，由应用层写入（跨 SQL Server/SQLite 一致）
IF COL_LENGTH('archive_item', 'url_hash') IS NULL
BEGIN
    ALTER TABLE [archive_item] ADD [url_hash] binary(16) NULL;
END
GO
-- 回填存量（与扫描器同一算法；URL 超长/空值时跳过，NULL 不参与唯一性）
UPDATE i SET [url_hash] = CONVERT(binary(16), HASHBYTES('MD5', LOWER(i.[site_url]) + N'|' + LOWER(i.[original_url])))
FROM [archive_item] i
WHERE i.[url_hash] IS NULL AND i.[site_url] IS NOT NULL AND i.[original_url] IS NOT NULL;
GO
-- 幂等键唯一索引。注意：**存量库可能已有重复**（同一 site_url+original_url 的历史重复行），
-- 此时直接建唯一索引会以 SQL 1505 失败并中断迁移（实测在农场存量库上发生，20,170 行里存在重复键）。
-- 处理原则：**迁移不删业务数据**——有重复则建非唯一索引并打印告警，由运维按 sql/40 报告脚本评估后再人工去重。
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_archive_item_site_url' AND object_id = OBJECT_ID('archive_item'))
BEGIN
    DECLARE @dupGroups bigint;
    SELECT @dupGroups = COUNT_BIG(*) FROM (
        SELECT [url_hash] FROM [archive_item]
        WHERE [url_hash] IS NOT NULL
        GROUP BY [url_hash] HAVING COUNT_BIG(*) > 1) d;

    IF @dupGroups = 0
    BEGIN
        -- 过滤索引：url_hash 为 NULL 的行（历史数据/EF 未计算）不参与唯一性；SQL Server 唯一索引默认只允许一个 NULL，
        -- 若不用过滤索引，多个 NULL 行（如 seed demo 数据）会违反约束。应用层写入时计算 url_hash。
        CREATE UNIQUE INDEX [ux_archive_item_site_url] ON [archive_item] ([url_hash]) WHERE [url_hash] IS NOT NULL;
        PRINT '已创建唯一索引 ux_archive_item_site_url';
    END
    ELSE
    BEGIN
        CREATE INDEX [ux_archive_item_site_url] ON [archive_item] ([url_hash]) WHERE [url_hash] IS NOT NULL;
        PRINT 'WARNING: archive_item 存在 ' + CAST(@dupGroups AS nvarchar(20))
            + ' 组重复幂等键，已退化为非唯一索引；请运行 sql/40_archive_item_dedupe_report.sql 评估后再建唯一索引。';
    END
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_archive_item_site_status' AND object_id = OBJECT_ID('archive_item'))
BEGIN
    -- 与 sql/01 的 ix_archive_item_status（单列 [status]）区分：组合索引 (site_url, status) 供 claim/监控按 site+status 过滤
    CREATE INDEX [ix_archive_item_site_status] ON [archive_item] ([site_url], [status]);
END
GO

-- ---------- 4. archive_agent_worker（worker 级心跳）----------
IF OBJECT_ID('archive_agent_worker', 'U') IS NULL
BEGIN
    CREATE TABLE [archive_agent_worker] (
        [id] bigint NOT NULL IDENTITY,
        [agent_id] nvarchar(100) NOT NULL,          -- 所属 Agent（= server_node.agent_id）
        [site_url] nvarchar(1000) NULL,             -- 网站集归属（冗余，便于按 site 查询）
        [worker_slot] int NOT NULL,                 -- 槽位号 1..WorkerSlots
        [status] nvarchar(30) NOT NULL,             -- Running / Idle / Claiming / Stale / Offline
        [current_job_id] bigint NULL,               -- 当前任务
        [processed_bytes] bigint NOT NULL DEFAULT 0,
        [bytes_per_second] bigint NULL,             -- 吞吐
        [success_count] int NOT NULL DEFAULT 0,     -- 本进程累计成功任务数
        [failure_count] int NOT NULL DEFAULT 0,
        [last_error] nvarchar(2000) NULL,
        [heartbeat_at] datetime2 NULL,              -- 最近心跳
        [lease_expires_at] datetime2 NULL,          -- 租约到期（= heartbeat_at + WorkerLeaseSeconds）
        [started_at] datetime2 NULL,                -- 进程启动时间
        CONSTRAINT [pk_archive_agent_worker] PRIMARY KEY ([id]),
        CONSTRAINT [uq_archive_agent_worker] UNIQUE ([agent_id], [worker_slot])
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_archive_agent_worker_site' AND object_id = OBJECT_ID('archive_agent_worker'))
BEGIN
    CREATE INDEX [ix_archive_agent_worker_site] ON [archive_agent_worker] ([site_url], [status]);
END
GO

-- ---------- 5. archive_scan_state（扫描水位/断点续扫）----------
IF OBJECT_ID('archive_scan_state', 'U') IS NULL
BEGIN
    CREATE TABLE [archive_scan_state] (
        [policy_id] bigint NOT NULL,                -- 绑定 archive_policy.id，一策略一行
        [site_url] nvarchar(500) NOT NULL,
        [scan_status] nvarchar(30) NOT NULL,        -- Idle / Running / Paused / Failed
        [watermark_utc] datetime2 NULL,             -- 增量水位：只扫 modified_time > watermark 的文件
        [next_page_token] nvarchar(200) NULL,       -- SOM 分页游标（断点续扫）
        [last_scan_started_utc] datetime2 NULL,
        [last_scan_completed_utc] datetime2 NULL,
        [items_scanned_total] bigint NOT NULL DEFAULT 0,   -- 本轮已扫描文件数
        [items_queued_total] bigint NOT NULL DEFAULT 0,    -- 本轮已入队任务数
        [last_error] nvarchar(2000) NULL,
        CONSTRAINT [pk_archive_scan_state] PRIMARY KEY ([policy_id])
    );
END
GO
