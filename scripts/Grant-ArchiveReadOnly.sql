-- ============================================================
-- 归档只读账号（PRD v3 R11）——DBA 手工执行参考
-- 用途：FastScan 读取内容库 AllDocs、访问采集读取监控库；**只读，不允许任何写**。
-- 说明：PowerShell 版 scripts/Grant-ArchiveReadOnly.ps1 会自动执行等价语句（幂等、口令来自环境变量）。
-- 执行位置：SQL Server 实例 master / 各目标库
-- ============================================================

-- ---------- 1. 服务器级登录（口令由 DBA 设定，遵循密码策略） ----------
-- CREATE LOGIN [archive_ro] WITH PASSWORD = N'<由密钥库下发>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = [master];
-- GO
-- ALTER LOGIN [archive_ro] ENABLE;
-- GO

-- ---------- 2. 监控库（SharePointMonitoring）只读 ----------
USE [SharePointMonitoring];
GO
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'archive_ro')
    CREATE USER [archive_ro] FOR LOGIN [archive_ro];
GO
ALTER ROLE [db_datareader] ADD MEMBER [archive_ro];
GO
-- 明确拒绝写（双保险）。注意：不要 DENY CONTROL——它包含 CONNECT，会让账号连不上库。
GRANT CONNECT TO [archive_ro];
DENY INSERT, UPDATE, DELETE ON DATABASE::[SharePointMonitoring] TO [archive_ro];
DENY ALTER, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION ON DATABASE::[SharePointMonitoring] TO [archive_ro];
GO

-- ---------- 3. 内容库（示例：WSS_Content_IncSyncSim）只读 ----------
-- 注意：只允许 archive_ro 读取 AllDocs/Webs/Lists/Sites 等；**绝不授予 db_datawriter**
USE [WSS_Content_IncSyncSim];
GO
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'archive_ro')
    CREATE USER [archive_ro] FOR LOGIN [archive_ro];
GO
ALTER ROLE [db_datareader] ADD MEMBER [archive_ro];
GO
GRANT CONNECT TO [archive_ro];
DENY INSERT, UPDATE, DELETE ON DATABASE::[WSS_Content_IncSyncSim] TO [archive_ro];
DENY ALTER, CREATE TABLE, CREATE VIEW, CREATE PROCEDURE, CREATE FUNCTION ON DATABASE::[WSS_Content_IncSyncSim] TO [archive_ro];
GO

-- ---------- 4. 核对：应只看到 db_datareader ----------
SELECT DB_NAME() AS db, u.name AS principal, r.name AS role_name
FROM sys.database_role_members m
JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
WHERE u.name = N'archive_ro';
GO
