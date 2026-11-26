-- 55_sql_performance.sql
-- SQL Server 实例级容量指标：CPU、Batch Requests、缓存、PLE、连接/锁等待。
-- 独立 TVP/存储过程，和现有 SqlCollector 主批处理解耦；按时间幂等。
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.sql_perf_1min', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.sql_perf_1min
    (
        id                          bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_sql_perf_1min PRIMARY KEY,
        collect_time                datetime2 NOT NULL,
        sql_server_id               bigint NOT NULL,
        cpu_percent                 decimal(10,2) NULL,
        memory_used_mb              bigint NULL,
        batch_requests_per_sec      decimal(18,2) NULL,
        transactions_per_sec        decimal(18,2) NULL,
        compilations_per_sec        decimal(18,2) NULL,
        recompilations_per_sec      decimal(18,2) NULL,
        buffer_cache_hit_ratio      decimal(10,2) NULL,
        page_life_expectancy_sec    bigint NULL,
        user_connections            int NULL,
        lock_waits_per_sec          decimal(18,2) NULL,
        latch_waits_per_sec         decimal(18,2) NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'ux_sql_perf_bucket_server'
      AND object_id = OBJECT_ID(N'dbo.sql_perf_1min')
)
    CREATE UNIQUE INDEX ux_sql_perf_bucket_server
        ON dbo.sql_perf_1min(collect_time, sql_server_id);
GO

IF OBJECT_ID(N'dbo.sql_perf_hourly', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.sql_perf_hourly
    (
        id                              bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_sql_perf_hourly PRIMARY KEY,
        bucket_start                    datetime2 NOT NULL,
        sql_server_id                   bigint NOT NULL,
        sample_count                    int NOT NULL,
        cpu_avg                         decimal(10,2) NULL,
        cpu_p95                         decimal(10,2) NULL,
        cpu_max                         decimal(10,2) NULL,
        memory_used_avg_mb              bigint NULL,
        batch_requests_avg              decimal(18,2) NULL,
        batch_requests_p95              decimal(18,2) NULL,
        transactions_avg                decimal(18,2) NULL,
        compilations_avg                decimal(18,2) NULL,
        recompilations_avg              decimal(18,2) NULL,
        buffer_cache_hit_ratio_avg      decimal(10,2) NULL,
        page_life_expectancy_min_sec    bigint NULL,
        page_life_expectancy_avg_sec    bigint NULL,
        user_connections_avg            int NULL,
        user_connections_peak           int NULL,
        lock_waits_p95                  decimal(18,2) NULL,
        latch_waits_p95                 decimal(18,2) NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'ux_sql_perf_hourly_bucket_server'
      AND object_id = OBJECT_ID(N'dbo.sql_perf_hourly')
)
    CREATE UNIQUE INDEX ux_sql_perf_hourly_bucket_server
        ON dbo.sql_perf_hourly(bucket_start, sql_server_id);
GO

IF OBJECT_ID(N'ingest.usp_ingest_sql_perf_v1', N'P') IS NOT NULL
    DROP PROCEDURE ingest.usp_ingest_sql_perf_v1;
GO

IF TYPE_ID(N'ingest.SqlPerfV1') IS NOT NULL
    DROP TYPE ingest.SqlPerfV1;
GO

CREATE TYPE ingest.SqlPerfV1 AS TABLE
(
    collect_time                datetime2 NOT NULL,
    cpu_percent                 decimal(10,2) NULL,
    memory_used_mb              bigint NULL,
    batch_requests_per_sec      decimal(18,2) NULL,
    transactions_per_sec        decimal(18,2) NULL,
    compilations_per_sec        decimal(18,2) NULL,
    recompilations_per_sec      decimal(18,2) NULL,
    buffer_cache_hit_ratio      decimal(10,2) NULL,
    page_life_expectancy_sec    bigint NULL,
    user_connections            int NULL,
    lock_waits_per_sec          decimal(18,2) NULL,
    latch_waits_per_sec         decimal(18,2) NULL
);
GO

CREATE PROCEDURE ingest.usp_ingest_sql_perf_v1
    @batch_id nvarchar(100),
    @collector_id nvarchar(100),
    @sql_perf ingest.SqlPerfV1 READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @principal_name nvarchar(256) = ORIGINAL_LOGIN();
    DECLARE @bound_collector_id nvarchar(100);
    DECLARE @server_id bigint;
    SELECT @bound_collector_id = p.collector_id, @server_id = p.server_node_id
    FROM dbo.sql_collector_principal p
    INNER JOIN dbo.server_node s ON s.id = p.server_node_id
    WHERE p.principal_name = @principal_name
      AND p.enabled = 1
      AND s.agent_id = p.collector_id;

    IF @server_id IS NULL
        THROW 51210, N'当前 SQL 登录未绑定到有效 SqlCollector/ServerNode', 1;
    IF @bound_collector_id <> @collector_id
        THROW 51211, N'批次 CollectorId 与 SQL 登录授权身份不一致', 1;
    IF NULLIF(LTRIM(RTRIM(@batch_id)), N'') IS NULL OR LEN(@batch_id) > 100
        THROW 51212, N'batch_id 为空或超出 100 字符', 1;

    BEGIN TRY
        BEGIN TRANSACTION;
        INSERT INTO dbo.sql_perf_1min
        (
            collect_time, sql_server_id, cpu_percent, memory_used_mb,
            batch_requests_per_sec, transactions_per_sec, compilations_per_sec,
            recompilations_per_sec, buffer_cache_hit_ratio, page_life_expectancy_sec,
            user_connections, lock_waits_per_sec, latch_waits_per_sec
        )
        SELECT
            p.collect_time, @server_id, p.cpu_percent, p.memory_used_mb,
            p.batch_requests_per_sec, p.transactions_per_sec, p.compilations_per_sec,
            p.recompilations_per_sec, p.buffer_cache_hit_ratio, p.page_life_expectancy_sec,
            p.user_connections, p.lock_waits_per_sec, p.latch_waits_per_sec
        FROM @sql_perf p
        WHERE NOT EXISTS
        (
            SELECT 1 FROM dbo.sql_perf_1min t WITH (UPDLOCK, HOLDLOCK)
            WHERE t.sql_server_id = @server_id AND t.collect_time = p.collect_time
        );
        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

IF DATABASE_PRINCIPAL_ID(N'monitoring_sql_collector_ingest') IS NULL
    CREATE ROLE monitoring_sql_collector_ingest AUTHORIZATION dbo;
GO

GRANT EXECUTE ON OBJECT::ingest.usp_ingest_sql_perf_v1 TO monitoring_sql_collector_ingest;
GRANT EXECUTE, REFERENCES ON TYPE::ingest.SqlPerfV1 TO monitoring_sql_collector_ingest;
GO

-- 现场 SqlCollector 使用 Windows 集成身份；按实际存在的数据库主体补齐直授。
DECLARE @principal sysname;
DECLARE @sql nvarchar(max);
DECLARE principals CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM sys.database_principals
    WHERE type IN ('S', 'U', 'G')
      AND (name = N'monitoring_sql_collector_ingest'
           OR name LIKE N'spm_sql%'
           OR name IN (N'CONTOSO\svc-monitoring', N'NT AUTHORITY\SYSTEM', N'WIN-0HCOS5TO4J1$')
           OR name LIKE N'%WIN-0HCOS5TO4J1%');
OPEN principals;
FETCH NEXT FROM principals INTO @principal;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'
        GRANT EXECUTE ON OBJECT::ingest.usp_ingest_sql_perf_v1 TO ' + QUOTENAME(@principal) + N';
        GRANT EXECUTE, REFERENCES ON TYPE::ingest.SqlPerfV1 TO ' + QUOTENAME(@principal) + N';';
    EXEC sys.sp_executesql @sql;
    FETCH NEXT FROM principals INTO @principal;
END
CLOSE principals;
DEALLOCATE principals;
GO
