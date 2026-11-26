-- 56_request_quality.sql
-- 请求体验质量：P50/P75、慢请求阈值、静态/401 分口径、文件大小分档。
-- 独立批次表和存储过程，避免改写 Agent 主入库协议；同一 batch_id 重放幂等。
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.request_quality_5min', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.request_quality_5min
    (
        id                              bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_request_quality_5min PRIMARY KEY,
        bucket_start                    datetime2 NOT NULL,
        server_id                       bigint NOT NULL,
        web_application_id              bigint NULL,
        site_collection_id              bigint NULL,
        request_type                    nvarchar(50) NOT NULL,
        request_count                   bigint NOT NULL,
        dynamic_request_count           bigint NOT NULL,
        static_request_count            bigint NOT NULL,
        auth401_count                   bigint NOT NULL,
        avg_ms                          decimal(10,2) NOT NULL,
        p50_ms                          int NOT NULL,
        p75_ms                          int NOT NULL,
        p95_ms                          int NOT NULL,
        p99_ms                          int NOT NULL,
        max_ms                          int NOT NULL,
        slow1s_count                    bigint NOT NULL,
        slow3s_count                    bigint NOT NULL,
        slow5s_count                    bigint NOT NULL,
        file_size_small_count           bigint NOT NULL,
        file_size_1_10mb_count          bigint NOT NULL,
        file_size_10_100mb_count        bigint NOT NULL,
        file_size_over_100mb_count      bigint NOT NULL,
        percentile_quality              nvarchar(20) NOT NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'ix_request_quality_bucket_server_type'
      AND object_id = OBJECT_ID(N'dbo.request_quality_5min')
)
    CREATE INDEX ix_request_quality_bucket_server_type
        ON dbo.request_quality_5min(bucket_start, server_id, request_type);
GO

IF OBJECT_ID(N'dbo.request_quality_batch', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.request_quality_batch
    (
        batch_id nvarchar(100) NOT NULL
            CONSTRAINT pk_request_quality_batch PRIMARY KEY,
        received_at datetime2 NOT NULL
    );
END
GO

IF OBJECT_ID(N'ingest.usp_ingest_request_quality_v1', N'P') IS NOT NULL
    DROP PROCEDURE ingest.usp_ingest_request_quality_v1;
GO

IF TYPE_ID(N'ingest.RequestQualityV1') IS NOT NULL
    DROP TYPE ingest.RequestQualityV1;
GO

CREATE TYPE ingest.RequestQualityV1 AS TABLE
(
    bucket_start                    datetime2 NOT NULL,
    web_application_id              bigint NULL,
    site_collection_id              bigint NULL,
    request_type                    nvarchar(50) NOT NULL,
    request_count                   bigint NOT NULL,
    dynamic_request_count           bigint NOT NULL,
    static_request_count            bigint NOT NULL,
    auth401_count                   bigint NOT NULL,
    avg_ms                          decimal(10,2) NOT NULL,
    p50_ms                          int NOT NULL,
    p75_ms                          int NOT NULL,
    p95_ms                          int NOT NULL,
    p99_ms                          int NOT NULL,
    max_ms                          int NOT NULL,
    slow1s_count                    bigint NOT NULL,
    slow3s_count                    bigint NOT NULL,
    slow5s_count                    bigint NOT NULL,
    file_size_small_count           bigint NOT NULL,
    file_size_1_10mb_count          bigint NOT NULL,
    file_size_10_100mb_count        bigint NOT NULL,
    file_size_over_100mb_count      bigint NOT NULL,
    percentile_quality              nvarchar(20) NOT NULL
);
GO

CREATE PROCEDURE ingest.usp_ingest_request_quality_v1
    @batch_id nvarchar(100),
    @agent_id nvarchar(100),
    @quality ingest.RequestQualityV1 READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @principal_name nvarchar(256) = ORIGINAL_LOGIN();
    DECLARE @bound_agent_id nvarchar(100);
    DECLARE @server_id bigint;
    SELECT @bound_agent_id = p.agent_id, @server_id = p.server_node_id
    FROM dbo.agent_sql_principal p
    INNER JOIN dbo.server_node s ON s.id = p.server_node_id
    WHERE p.principal_name = @principal_name
      AND p.agent_id = @agent_id
      AND p.enabled = 1
      AND s.agent_id = p.agent_id;

    IF @server_id IS NULL
        THROW 51220, N'当前 SQL 登录未绑定到有效 Monitoring Agent/ServerNode', 1;
    IF @bound_agent_id <> @agent_id
        THROW 51221, N'批次 AgentId 与 SQL 登录授权身份不一致', 1;
    IF NULLIF(LTRIM(RTRIM(@batch_id)), N'') IS NULL OR LEN(@batch_id) > 100
        THROW 51222, N'batch_id 为空或超出 100 字符', 1;
    IF EXISTS (SELECT 1 FROM @quality WHERE request_count < 0 OR dynamic_request_count < 0
                                      OR static_request_count < 0 OR auth401_count < 0)
        THROW 51223, N'请求质量批次包含负数', 1;

    BEGIN TRY
        BEGIN TRANSACTION;
        IF EXISTS (SELECT 1 FROM dbo.request_quality_batch WITH (UPDLOCK, HOLDLOCK)
                   WHERE batch_id = @batch_id)
        BEGIN
            COMMIT TRANSACTION;
            RETURN;
        END

        DECLARE @agg TABLE
        (
            bucket_start datetime2 NOT NULL,
            web_application_id bigint NULL,
            site_collection_id bigint NULL,
            request_type nvarchar(50) NOT NULL,
            request_count bigint NOT NULL,
            dynamic_request_count bigint NOT NULL,
            static_request_count bigint NOT NULL,
            auth401_count bigint NOT NULL,
            avg_ms decimal(10,2) NOT NULL,
            p50_ms int NOT NULL,
            p75_ms int NOT NULL,
            p95_ms int NOT NULL,
            p99_ms int NOT NULL,
            max_ms int NOT NULL,
            slow1s_count bigint NOT NULL,
            slow3s_count bigint NOT NULL,
            slow5s_count bigint NOT NULL,
            file_size_small_count bigint NOT NULL,
            file_size_1_10mb_count bigint NOT NULL,
            file_size_10_100mb_count bigint NOT NULL,
            file_size_over_100mb_count bigint NOT NULL,
            percentile_quality nvarchar(20) NOT NULL
        );
        INSERT INTO @agg
        SELECT bucket_start, web_application_id, site_collection_id, request_type,
               SUM(request_count), SUM(dynamic_request_count), SUM(static_request_count), SUM(auth401_count),
               CAST(CASE WHEN SUM(request_count) = 0 THEN 0
                         ELSE SUM(CAST(avg_ms AS decimal(38,6)) * request_count) / SUM(request_count) END AS decimal(10,2)),
               MAX(p50_ms), MAX(p75_ms), MAX(p95_ms), MAX(p99_ms), MAX(max_ms),
               SUM(slow1s_count), SUM(slow3s_count), SUM(slow5s_count),
               SUM(file_size_small_count), SUM(file_size_1_10mb_count),
               SUM(file_size_10_100mb_count), SUM(file_size_over_100mb_count),
               CASE WHEN COUNT_BIG(*) > 1 THEN N'Approximate' ELSE MAX(percentile_quality) END
        FROM @quality
        GROUP BY bucket_start, web_application_id, site_collection_id, request_type;

        UPDATE t SET
            t.avg_ms = CAST(CASE WHEN t.request_count + s.request_count = 0 THEN 0
                                  ELSE (CAST(t.avg_ms AS decimal(38,6)) * t.request_count
                                        + CAST(s.avg_ms AS decimal(38,6)) * s.request_count)
                                       / (t.request_count + s.request_count) END AS decimal(10,2)),
            t.request_count = t.request_count + s.request_count,
            t.dynamic_request_count = t.dynamic_request_count + s.dynamic_request_count,
            t.static_request_count = t.static_request_count + s.static_request_count,
            t.auth401_count = t.auth401_count + s.auth401_count,
            t.p50_ms = CASE WHEN t.p50_ms > s.p50_ms THEN t.p50_ms ELSE s.p50_ms END,
            t.p75_ms = CASE WHEN t.p75_ms > s.p75_ms THEN t.p75_ms ELSE s.p75_ms END,
            t.p95_ms = CASE WHEN t.p95_ms > s.p95_ms THEN t.p95_ms ELSE s.p95_ms END,
            t.p99_ms = CASE WHEN t.p99_ms > s.p99_ms THEN t.p99_ms ELSE s.p99_ms END,
            t.max_ms = CASE WHEN t.max_ms > s.max_ms THEN t.max_ms ELSE s.max_ms END,
            t.slow1s_count = t.slow1s_count + s.slow1s_count,
            t.slow3s_count = t.slow3s_count + s.slow3s_count,
            t.slow5s_count = t.slow5s_count + s.slow5s_count,
            t.file_size_small_count = t.file_size_small_count + s.file_size_small_count,
            t.file_size_1_10mb_count = t.file_size_1_10mb_count + s.file_size_1_10mb_count,
            t.file_size_10_100mb_count = t.file_size_10_100mb_count + s.file_size_10_100mb_count,
            t.file_size_over_100mb_count = t.file_size_over_100mb_count + s.file_size_over_100mb_count,
            t.percentile_quality = CASE WHEN t.request_count > 0 AND s.request_count > 0
                                        THEN N'Approximate' ELSE s.percentile_quality END
        FROM dbo.request_quality_5min t WITH (UPDLOCK, HOLDLOCK)
        JOIN @agg s ON t.server_id = @server_id
                   AND t.bucket_start = s.bucket_start
                   AND ISNULL(t.web_application_id, -1) = ISNULL(s.web_application_id, -1)
                   AND ISNULL(t.site_collection_id, -1) = ISNULL(s.site_collection_id, -1)
                   AND t.request_type = s.request_type;

        INSERT INTO dbo.request_quality_5min
        (bucket_start, server_id, web_application_id, site_collection_id, request_type,
         request_count, dynamic_request_count, static_request_count, auth401_count, avg_ms,
         p50_ms, p75_ms, p95_ms, p99_ms, max_ms, slow1s_count, slow3s_count, slow5s_count,
         file_size_small_count, file_size_1_10mb_count, file_size_10_100mb_count,
         file_size_over_100mb_count, percentile_quality)
        SELECT s.bucket_start, @server_id, s.web_application_id, s.site_collection_id, s.request_type,
               s.request_count, s.dynamic_request_count, s.static_request_count, s.auth401_count, s.avg_ms,
               s.p50_ms, s.p75_ms, s.p95_ms, s.p99_ms, s.max_ms, s.slow1s_count, s.slow3s_count, s.slow5s_count,
               s.file_size_small_count, s.file_size_1_10mb_count, s.file_size_10_100mb_count,
               s.file_size_over_100mb_count, s.percentile_quality
        FROM @agg s
        WHERE NOT EXISTS
        (
            SELECT 1 FROM dbo.request_quality_5min t WITH (UPDLOCK, HOLDLOCK)
            WHERE t.server_id = @server_id
              AND t.bucket_start = s.bucket_start
              AND ISNULL(t.web_application_id, -1) = ISNULL(s.web_application_id, -1)
              AND ISNULL(t.site_collection_id, -1) = ISNULL(s.site_collection_id, -1)
              AND t.request_type = s.request_type
        );

        INSERT dbo.request_quality_batch(batch_id, received_at) VALUES(@batch_id, SYSUTCDATETIME());
        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

IF OBJECT_ID(N'dbo.capacity_hourly', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.capacity_hourly', N'p50_ms') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD p50_ms int NOT NULL CONSTRAINT df_capacity_hourly_p50_ms DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'p75_ms') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD p75_ms int NOT NULL CONSTRAINT df_capacity_hourly_p75_ms DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'slow1s_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD slow1s_count bigint NOT NULL CONSTRAINT df_capacity_hourly_slow1s DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'slow3s_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD slow3s_count bigint NOT NULL CONSTRAINT df_capacity_hourly_slow3s DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'slow5s_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD slow5s_count bigint NOT NULL CONSTRAINT df_capacity_hourly_slow5s DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'static_request_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD static_request_count bigint NOT NULL CONSTRAINT df_capacity_hourly_static DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'auth401_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD auth401_count bigint NOT NULL CONSTRAINT df_capacity_hourly_auth401 DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'file_size_small_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD file_size_small_count bigint NOT NULL CONSTRAINT df_capacity_hourly_file_small DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'file_size_1_10mb_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD file_size_1_10mb_count bigint NOT NULL CONSTRAINT df_capacity_hourly_file_1_10 DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'file_size_10_100mb_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD file_size_10_100mb_count bigint NOT NULL CONSTRAINT df_capacity_hourly_file_10_100 DEFAULT(0);
    IF COL_LENGTH(N'dbo.capacity_hourly', N'file_size_over_100mb_count') IS NULL
        ALTER TABLE dbo.capacity_hourly ADD file_size_over_100mb_count bigint NOT NULL CONSTRAINT df_capacity_hourly_file_over_100 DEFAULT(0);
END
GO

IF DATABASE_PRINCIPAL_ID(N'monitoring_agent_ingest') IS NULL
    CREATE ROLE monitoring_agent_ingest AUTHORIZATION dbo;
GO

GRANT EXECUTE ON OBJECT::ingest.usp_ingest_request_quality_v1 TO monitoring_agent_ingest;
GRANT EXECUTE, REFERENCES ON TYPE::ingest.RequestQualityV1 TO monitoring_agent_ingest;
GO

DECLARE @principal sysname;
DECLARE @sql nvarchar(max);
DECLARE principals CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM sys.database_principals
    WHERE type IN ('S', 'U', 'G')
      AND (name LIKE N'spm_agent%' OR name = N'CONTOSO\svc-monitoring'
           OR name = N'WIN-0HCOS5TO4J1$');
OPEN principals;
FETCH NEXT FROM principals INTO @principal;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'
        GRANT EXECUTE ON OBJECT::ingest.usp_ingest_request_quality_v1 TO ' + QUOTENAME(@principal) + N';
        GRANT EXECUTE, REFERENCES ON TYPE::ingest.RequestQualityV1 TO ' + QUOTENAME(@principal) + N';';
    EXEC sys.sp_executesql @sql;
    FETCH NEXT FROM principals INTO @principal;
END
CLOSE principals;
DEALLOCATE principals;
GO
