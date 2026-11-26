-- ============================================================================
-- Upgrade 69: allow one existing SQL login to serve multiple WFE/APP agents.
--
-- The binding remains identity-bound per AgentId. The unique key changes from:
--   (principal_name)
-- to:
--   (principal_name, agent_id)
--
-- Every agent-facing ingestion procedure must therefore filter by both the
-- original SQL login and the AgentId supplied in the batch.
-- ============================================================================

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE [object_id] = OBJECT_ID(N'[dbo].[agent_sql_principal]')
      AND [name] = N'ux_agent_sql_principal_name'
)
    DROP INDEX [ux_agent_sql_principal_name] ON [dbo].[agent_sql_principal];
GO

IF NOT EXISTS (
    SELECT 1
    FROM sys.indexes
    WHERE [object_id] = OBJECT_ID(N'[dbo].[agent_sql_principal]')
      AND [name] = N'ux_agent_sql_principal_name_agent'
)
    CREATE UNIQUE INDEX [ux_agent_sql_principal_name_agent]
        ON [dbo].[agent_sql_principal]([principal_name], [agent_id]);
GO

-- 26/30: the final v1 definition includes the app-pool/service additions from 30.
IF OBJECT_ID(N'[ingest].[usp_ingest_monitoring_batch_v1]') IS NOT NULL
BEGIN
    DECLARE @definition nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'[ingest].[usp_ingest_monitoring_batch_v1]'));
    IF LEFT(LTRIM(@definition), 200) NOT LIKE N'%OR ALTER PROCEDURE%'
        SET @definition = STUFF(@definition, PATINDEX(N'%PROCEDURE%', @definition), LEN(N'PROCEDURE'), N'OR ALTER PROCEDURE');
    IF CHARINDEX(N'p.[agent_id] = @agent_id', @definition) = 0
        SET @definition = REPLACE(
            @definition,
            N'WHERE p.[principal_name] = @principal_name',
            N'WHERE p.[principal_name] = @principal_name AND p.[agent_id] = @agent_id');
    IF CHARINDEX(N'p.[agent_id] = @agent_id', @definition) = 0
        THROW 51269, N'Unable to patch usp_ingest_monitoring_batch_v1 for shared SQL login', 1;
    EXEC sys.sp_executesql @definition;
END
GO

-- 53/63 define the advanced-performance procedures with no spaces in their
-- binding predicate.
IF OBJECT_ID(N'[ingest].[usp_ingest_server_perf_advanced_v1]') IS NOT NULL
BEGIN
    DECLARE @definition nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'[ingest].[usp_ingest_server_perf_advanced_v1]'));
    IF LEFT(LTRIM(@definition), 200) NOT LIKE N'%OR ALTER PROCEDURE%'
        SET @definition = STUFF(@definition, PATINDEX(N'%PROCEDURE%', @definition), LEN(N'PROCEDURE'), N'OR ALTER PROCEDURE');
    IF CHARINDEX(N'p.agent_id=@agent_id', @definition) = 0
    BEGIN
        SET @definition = REPLACE(
            @definition,
            N'WHERE p.principal_name=@principal_name',
            N'WHERE p.principal_name=@principal_name AND p.agent_id=@agent_id');
        IF CHARINDEX(N'p.agent_id=@agent_id', @definition) = 0
            SET @definition = REPLACE(
                @definition,
                N'WHERE p.principal_name = @principal_name',
                N'WHERE p.principal_name = @principal_name AND p.agent_id = @agent_id');
    END
    IF CHARINDEX(N'p.agent_id=@agent_id', @definition) = 0
       AND CHARINDEX(N'p.agent_id = @agent_id', @definition) = 0
        THROW 51271, N'Unable to patch usp_ingest_server_perf_advanced_v1 for shared SQL login', 1;
    EXEC sys.sp_executesql @definition;
END
GO

-- 56: request-quality ingestion.
IF OBJECT_ID(N'[ingest].[usp_ingest_request_quality_v1]') IS NOT NULL
BEGIN
    DECLARE @definition nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'[ingest].[usp_ingest_request_quality_v1]'));
    IF LEFT(LTRIM(@definition), 200) NOT LIKE N'%OR ALTER PROCEDURE%'
        SET @definition = STUFF(@definition, PATINDEX(N'%PROCEDURE%', @definition), LEN(N'PROCEDURE'), N'OR ALTER PROCEDURE');
    IF CHARINDEX(N'p.agent_id = @agent_id', @definition) = 0
        SET @definition = REPLACE(
            @definition,
            N'WHERE p.principal_name = @principal_name',
            N'WHERE p.principal_name = @principal_name AND p.agent_id = @agent_id');
    IF CHARINDEX(N'p.agent_id = @agent_id', @definition) = 0
        THROW 51272, N'Unable to patch usp_ingest_request_quality_v1 for shared SQL login', 1;
    EXEC sys.sp_executesql @definition;
END
GO

-- 68: Process Activity direct write.
IF OBJECT_ID(N'[ingest].[usp_process_activity_v1]') IS NOT NULL
BEGIN
    DECLARE @definition nvarchar(max) = OBJECT_DEFINITION(OBJECT_ID(N'[ingest].[usp_process_activity_v1]'));
    IF LEFT(LTRIM(@definition), 200) NOT LIKE N'%OR ALTER PROCEDURE%'
        SET @definition = STUFF(@definition, PATINDEX(N'%PROCEDURE%', @definition), LEN(N'PROCEDURE'), N'OR ALTER PROCEDURE');
    IF CHARINDEX(N'p.agent_id=@agent_id', @definition) = 0
        SET @definition = REPLACE(
            @definition,
            N'WHERE p.principal_name=ORIGINAL_LOGIN() AND p.enabled=1',
            N'WHERE p.principal_name=ORIGINAL_LOGIN() AND p.agent_id=@agent_id AND p.enabled=1');
    IF CHARINDEX(N'p.agent_id=@agent_id', @definition) = 0
        THROW 51273, N'Unable to patch usp_process_activity_v1 for shared SQL login', 1;
    EXEC sys.sp_executesql @definition;
END
GO
