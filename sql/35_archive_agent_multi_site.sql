-- ============================================================
-- 升级脚本 35：一机一 Agent + 多网站集绑定（PRD v3 R6）
-- 内容：
--   1. server_node.machine_name / agent_role：物理服务器名与 Agent 角色
--   2. archive_agent_worker.machine_name / agent_version：按服务器聚合槽位与版本漂移检测
--   3. archive_agent_site：Agent ↔ 网站集绑定（claim 按本表过滤，一机一 Agent 可绑多站点）
-- 用法：在 SharePointMonitoring 库执行。全部幂等，可重复执行。
-- ============================================================

-- ---------- 1. server_node ----------
IF COL_LENGTH('server_node', 'machine_name') IS NULL
BEGIN
    ALTER TABLE [server_node] ADD [machine_name] nvarchar(200) NULL;
END
GO
IF COL_LENGTH('server_node', 'agent_role') IS NULL
BEGIN
    ALTER TABLE [server_node] ADD [agent_role] nvarchar(50) NULL;
END
GO

-- ---------- 2. archive_agent_worker ----------
IF COL_LENGTH('archive_agent_worker', 'machine_name') IS NULL
BEGIN
    ALTER TABLE [archive_agent_worker] ADD [machine_name] nvarchar(200) NULL;
END
GO
IF COL_LENGTH('archive_agent_worker', 'agent_version') IS NULL
BEGIN
    ALTER TABLE [archive_agent_worker] ADD [agent_version] nvarchar(50) NULL;
END
GO

-- ---------- 3. archive_agent_site ----------
IF OBJECT_ID('archive_agent_site', 'U') IS NULL
BEGIN
    CREATE TABLE [archive_agent_site] (
        [id]           bigint IDENTITY(1,1) NOT NULL,
        [agent_id]     nvarchar(100)  NOT NULL,
        [site_url]     nvarchar(1000) NOT NULL,
        [machine_name] nvarchar(200)  NULL,
        [updated_at]   datetime2      NOT NULL,
        CONSTRAINT [pk_archive_agent_site] PRIMARY KEY ([id])
    );
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_archive_agent_site' AND object_id = OBJECT_ID('archive_agent_site'))
BEGIN
    CREATE UNIQUE INDEX [ux_archive_agent_site] ON [archive_agent_site] ([agent_id], [site_url]);
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_archive_agent_site_url' AND object_id = OBJECT_ID('archive_agent_site'))
BEGIN
    CREATE INDEX [ix_archive_agent_site_url] ON [archive_agent_site] ([site_url]);
END
GO

-- 回填：旧版单站点 Agent 的绑定关系（server_node.site_url → archive_agent_site）
INSERT INTO [archive_agent_site] ([agent_id], [site_url], [machine_name], [updated_at])
SELECT n.[agent_id], n.[site_url], n.[machine_name], SYSUTCDATETIME()
FROM [server_node] n
WHERE n.[server_role] = N'ARCHIVE'
  AND n.[agent_id] IS NOT NULL
  AND n.[site_url] IS NOT NULL
  AND NOT EXISTS (
      SELECT 1 FROM [archive_agent_site] s
      WHERE s.[agent_id] = n.[agent_id] AND s.[site_url] = n.[site_url]);
GO

-- 观测索引：按站点集合 claim / 按站点查 Agent
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ix_server_node_machine' AND object_id = OBJECT_ID('server_node'))
BEGIN
    CREATE INDEX [ix_server_node_machine] ON [server_node] ([machine_name], [agent_role]);
END
GO
