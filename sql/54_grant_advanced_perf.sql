-- 54_grant_advanced_perf.sql
-- 高级 WFE 入库过程/类型授权。每个 WFE Agent 使用独立 SQL 登录，
-- 不能只授权给角色；按现有 spm_agent_* 登录和统一角色同时授权。
SET XACT_ABORT ON;
GO

DECLARE @principal sysname;
DECLARE @sql nvarchar(max);
DECLARE principals CURSOR LOCAL FAST_FORWARD FOR
    SELECT name
    FROM sys.database_principals
    WHERE type IN ('S', 'U', 'G')
      AND (name = N'monitoring_agent_ingest' OR name LIKE N'spm_agent[_]%');

OPEN principals;
FETCH NEXT FROM principals INTO @principal;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'
        IF OBJECT_ID(N''ingest.usp_ingest_server_perf_advanced_v1'', N''P'') IS NOT NULL
            GRANT EXECUTE ON OBJECT::ingest.usp_ingest_server_perf_advanced_v1 TO ' + QUOTENAME(@principal) + N';
        IF TYPE_ID(N''ingest.ServerPerfDetailV1'') IS NOT NULL
            GRANT EXECUTE, REFERENCES ON TYPE::ingest.ServerPerfDetailV1 TO ' + QUOTENAME(@principal) + N';
        IF TYPE_ID(N''ingest.W3wpProcessV1'') IS NOT NULL
            GRANT EXECUTE, REFERENCES ON TYPE::ingest.W3wpProcessV1 TO ' + QUOTENAME(@principal) + N';';
    EXEC sys.sp_executesql @sql;
    FETCH NEXT FROM principals INTO @principal;
END
CLOSE principals;
DEALLOCATE principals;
GO
