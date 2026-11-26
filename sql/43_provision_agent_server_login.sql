-- ============================================================================
-- 43: 为一台新服务器预配 Monitoring.Agent 的 SQL 直写登录（多服务器 Agent 部署必需）
--
-- 背景（现场实测）：
--   ingest.usp_ingest_monitoring_batch_v1 用 ORIGINAL_LOGIN() 反查 dbo.agent_sql_principal，
--   而该表的 principal_name 与 agent_id 都是**唯一**索引 -> 一个 SQL 登录只能代表一台服务器。
--   所以第 2 台及以后的 WFE/APP 必须各自有一个 SQL 登录 + 一行绑定。
--   否则 Agent 会一直报：SQL 写入失败 BlockedConfiguration 51061（批次 AgentId 与 SQL 登录授权身份不一致）。
--
-- 执行者：需要 securityadmin/sysadmin（现场 archive_center 没有这两个角色，无法自助创建）。
-- 执行前请替换：@LoginName / @LoginPassword / @AgentId / @ServerNodeId
-- ============================================================================
SET NOCOUNT ON;
GO

-- 0) 可调参数（请按目标服务器修改）
DECLARE @LoginName     sysname       = N'spm_agent_16';
DECLARE @LoginPassword nvarchar(128) = N'<在此填写强口令>';
DECLARE @AgentId       nvarchar(100) = N'WIN-BTK47LMFDFJ';
DECLARE @ServerNodeId  bigint        = 69;
DECLARE @MonitoringDb  sysname       = N'SharePointMonitoring';

-- 1) 服务器级登录（不存在才创建）
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = @LoginName)
BEGIN
    DECLARE @mk nvarchar(max) =
        N'CREATE LOGIN ' + QUOTENAME(@LoginName) + N' WITH PASSWORD = N''' +
        REPLACE(@LoginPassword, N'''', N'''''') + N''', CHECK_POLICY = ON;';
    EXEC (@mk);
    PRINT N'已创建登录 ' + @LoginName;
END
ELSE PRINT N'登录已存在，跳过创建：' + @LoginName;
GO

-- 2) 数据库用户 + 直写存储过程/TVP 的 EXECUTE 权限（与 26 号脚本一致）
DECLARE @LoginName    sysname = N'spm_agent_16';
DECLARE @MonitoringDb sysname = N'SharePointMonitoring';
DECLARE @sql nvarchar(max) = N'
USE ' + QUOTENAME(@MonitoringDb) + N';
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N''' + @LoginName + N''')
    CREATE USER ' + QUOTENAME(@LoginName) + N' FOR LOGIN ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE ON OBJECT::[ingest].[usp_ingest_monitoring_batch_v1] TO ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[IisRequestRawV1]      TO ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[Request5minSummaryV1] TO ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[IisUserActivityV1]    TO ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[UlsLogRawV1]          TO ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[EventLogRawV1]        TO ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[ServerPerfV1]         TO ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[AppPoolStatusV1]      TO ' + QUOTENAME(@LoginName) + N';
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[ServiceStatusV1]      TO ' + QUOTENAME(@LoginName) + N';
';
EXEC (@sql);
PRINT N'已授予直写权限';
GO

-- 3) 身份绑定：登录 <-> AgentId <-> server_node（唯一约束：一个登录一台服务器）
DECLARE @LoginName2    sysname       = N'spm_agent_16';
DECLARE @AgentId2      nvarchar(100) = N'WIN-BTK47LMFDFJ';
DECLARE @ServerNodeId2 bigint        = 69;
USE [SharePointMonitoring];
IF NOT EXISTS (SELECT 1 FROM dbo.agent_sql_principal WHERE principal_name = @LoginName2)
    INSERT INTO dbo.agent_sql_principal (principal_name, agent_id, server_node_id, enabled)
    VALUES (@LoginName2, @AgentId2, @ServerNodeId2, 1);
ELSE
    UPDATE dbo.agent_sql_principal
       SET agent_id = @AgentId2, server_node_id = @ServerNodeId2, enabled = 1, updated_at = SYSUTCDATETIME()
     WHERE principal_name = @LoginName2;
PRINT N'已写入 agent_sql_principal 绑定';
GO

-- 4) 自检：应各返回 1 行；随后把 appsettings.json 的 SqlConnectionString 换成新登录并重启 Agent 服务
SELECT principal_name, agent_id, server_node_id, enabled
  FROM dbo.agent_sql_principal WHERE principal_name = N'spm_agent_16';
SELECT id, server_name, agent_id, status
  FROM dbo.server_node WHERE agent_id = N'WIN-BTK47LMFDFJ';
GO
