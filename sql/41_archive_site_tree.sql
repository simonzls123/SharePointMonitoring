-- 41) archive_site_tree：管理中心"选择归档目录"用的网站集目录树（2026-09-19）
--
-- 背景（现场口径对齐）：归档页原来的"从扫描结果选文件夹"必须先扫过才有数据，
-- 用户要求"管理中心能打开 SP 里所有网站集的树结构，然后选一个目录，在该目录里设定条件"。
-- 数据由 Agent 采集（配置库 SiteMap 全部网站集 + 内容库 AllDocs/Lists 目录），按站点整片覆盖上报。
-- 幂等：可重复执行。

IF OBJECT_ID(N'dbo.archive_site_tree', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.archive_site_tree
    (
        id            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_archive_site_tree PRIMARY KEY,
        agent_id      NVARCHAR(100)  NULL,
        site_url      NVARCHAR(1000) NOT NULL,
        site_path     NVARCHAR(1000) NULL,
        path          NVARCHAR(1000) NOT NULL,
        parent_path   NVARCHAR(1000) NULL,
        name          NVARCHAR(260)  NOT NULL,
        depth         INT            NOT NULL CONSTRAINT DF_archive_site_tree_depth DEFAULT(0),
        file_count    INT            NOT NULL CONSTRAINT DF_archive_site_tree_files DEFAULT(0),
        updated_at    DATETIME2(3)   NOT NULL CONSTRAINT DF_archive_site_tree_updated DEFAULT(SYSUTCDATETIME())
    );
    -- 站点 + 路径唯一：Agent 上报是"整片覆盖"（先删该站点旧行再插），唯一索引防止并发重复
    CREATE UNIQUE INDEX UX_archive_site_tree_site_path ON dbo.archive_site_tree(site_url, path);
    CREATE INDEX IX_archive_site_tree_site ON dbo.archive_site_tree(site_url);
END
GO
