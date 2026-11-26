-- ============================================================================
-- Upgrade 26: Monitoring.Agent direct SQL ingestion (no API / no EF data path)
--
-- Data plane:
--   Agent durable local queue -> encrypted TDS -> TVP stored procedure -> tables
-- Security:
--   ORIGINAL_LOGIN() plus AgentId selects one bound agent/server. Multiple agents
--   may deliberately share one SQL login in single-account deployments.
-- ============================================================================

IF SCHEMA_ID(N'ingest') IS NULL
    EXEC(N'CREATE SCHEMA [ingest] AUTHORIZATION [dbo]');
GO

IF OBJECT_ID(N'[dbo].[agent_sql_principal]', N'U') IS NULL
BEGIN
    CREATE TABLE [dbo].[agent_sql_principal]
    (
        [id] bigint IDENTITY(1,1) NOT NULL CONSTRAINT [pk_agent_sql_principal] PRIMARY KEY,
        [principal_name] nvarchar(256) NOT NULL,
        [agent_id] nvarchar(100) NOT NULL,
        [server_node_id] bigint NOT NULL,
        [enabled] bit NOT NULL CONSTRAINT [df_agent_sql_principal_enabled] DEFAULT (1),
        [created_at] datetime2 NOT NULL CONSTRAINT [df_agent_sql_principal_created_at] DEFAULT (SYSUTCDATETIME()),
        [updated_at] datetime2 NULL,
        CONSTRAINT [fk_agent_sql_principal_server_node]
            FOREIGN KEY ([server_node_id]) REFERENCES [dbo].[server_node]([id])
    );
END
GO

IF EXISTS (SELECT 1 FROM sys.indexes WHERE [object_id] = OBJECT_ID(N'[dbo].[agent_sql_principal]') AND [name] = N'ux_agent_sql_principal_name')
    DROP INDEX [ux_agent_sql_principal_name] ON [dbo].[agent_sql_principal];
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [object_id] = OBJECT_ID(N'[dbo].[agent_sql_principal]') AND [name] = N'ux_agent_sql_principal_name_agent')
    CREATE UNIQUE INDEX [ux_agent_sql_principal_name_agent] ON [dbo].[agent_sql_principal]([principal_name], [agent_id]);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [object_id] = OBJECT_ID(N'[dbo].[agent_sql_principal]') AND [name] = N'ux_agent_sql_principal_agent_id')
    CREATE UNIQUE INDEX [ux_agent_sql_principal_agent_id] ON [dbo].[agent_sql_principal]([agent_id]);
GO

IF TYPE_ID(N'ingest.IisRequestRawV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[IisRequestRawV1] AS TABLE
(
    [request_time] datetime2 NOT NULL,
    [cs_host] nvarchar(200) NULL,
    [cs_method] nvarchar(20) NULL,
    [uri_stem] nvarchar(2000) NOT NULL,
    [uri_query] nvarchar(2000) NULL,
    [username] nvarchar(256) NULL,
    [client_ip] nvarchar(100) NULL,
    [user_agent] nvarchar(1000) NULL,
    [referer] nvarchar(2000) NULL,
    [action] nvarchar(30) NULL,
    [status_code] int NOT NULL,
    [sub_status] int NOT NULL,
    [win32_status] bigint NOT NULL,
    [bytes_sent] bigint NOT NULL,
    [bytes_received] bigint NOT NULL,
    [time_taken_ms] int NOT NULL,
    [request_type] nvarchar(50) NULL,
    [site_collection_id] bigint NULL,
    [line_key] nvarchar(200) NOT NULL
)');
GO

IF TYPE_ID(N'ingest.Request5minSummaryV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[Request5minSummaryV1] AS TABLE
(
    [bucket_start] datetime2 NOT NULL,
    [web_application_id] bigint NULL,
    [site_collection_id] bigint NULL,
    [request_type] nvarchar(50) NOT NULL,
    [request_count] bigint NOT NULL,
    [error4xx_count] bigint NOT NULL,
    [error5xx_count] bigint NOT NULL,
    [status503_count] bigint NOT NULL,
    [avg_ms] decimal(10,2) NOT NULL,
    [p95_ms] int NOT NULL,
    [p99_ms] int NOT NULL,
    [max_ms] int NOT NULL,
    [bytes_sent] bigint NOT NULL,
    [unique_user_count] int NOT NULL,
    [percentile_quality] nvarchar(20) NOT NULL
)');
GO

IF TYPE_ID(N'ingest.IisUserActivityV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[IisUserActivityV1] AS TABLE
(
    [group_key] nvarchar(64) NOT NULL,
    [bucket_start] datetime2 NOT NULL,
    [web_application_id] bigint NULL,
    [site_collection_id] bigint NULL,
    [username] nvarchar(256) NOT NULL,
    [client_ip] nvarchar(100) NOT NULL,
    [client_family] nvarchar(50) NOT NULL,
    [client_confidence] nvarchar(20) NOT NULL,
    [action_group] nvarchar(50) NOT NULL,
    [is_web_dav] bit NOT NULL,
    [is_automation] bit NOT NULL,
    [request_count] bigint NOT NULL,
    [success_count] bigint NOT NULL,
    [failure_count] bigint NOT NULL,
    [error4xx_count] bigint NOT NULL,
    [error5xx_count] bigint NOT NULL,
    [web_dav_operation_count] bigint NOT NULL,
    [write_operation_count] bigint NOT NULL,
    [distinct_uri_count] int NOT NULL,
    [bytes_sent] bigint NOT NULL,
    [bytes_received] bigint NOT NULL,
    [first_seen_utc] datetime2 NOT NULL,
    [last_seen_utc] datetime2 NOT NULL,
    [sample_uri] nvarchar(2000) NULL,
    [sample_user_agent] nvarchar(1000) NULL
)');
GO

IF TYPE_ID(N'ingest.UlsLogRawV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[UlsLogRawV1] AS TABLE
(
    [timestamp] datetime2 NOT NULL,
    [process] nvarchar(200) NULL,
    [product] nvarchar(200) NULL,
    [category] nvarchar(200) NULL,
    [level] nvarchar(30) NULL,
    [correlation_id] nvarchar(64) NULL,
    [message] nvarchar(max) NULL,
    [server_name] nvarchar(100) NULL,
    [occurrence_count] int NOT NULL,
    [line_key] nvarchar(200) NOT NULL
)');
GO

IF TYPE_ID(N'ingest.EventLogRawV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[EventLogRawV1] AS TABLE
(
    [time_created] datetime2 NOT NULL,
    [log_name] nvarchar(100) NOT NULL,
    [event_id] int NOT NULL,
    [provider] nvarchar(200) NULL,
    [level] tinyint NOT NULL,
    [machine_name] nvarchar(200) NULL,
    [message] nvarchar(max) NULL,
    [correlation_activity_id] nvarchar(64) NULL,
    [line_key] nvarchar(200) NOT NULL
)');
GO

IF TYPE_ID(N'ingest.ServerPerfV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[ServerPerfV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [cpu_percent] decimal(10,2) NOT NULL,
    [processor_queue_length] decimal(10,2) NOT NULL,
    [memory_available_mb] bigint NOT NULL,
    [memory_available_percent] decimal(10,2) NOT NULL,
    [disk_free_percent_min] decimal(10,2) NOT NULL,
    [iis_current_connections] int NOT NULL,
    [aspnet_requests_queued] int NOT NULL,
    [aspnet_request_wait_time_ms] int NOT NULL
)');
GO

IF TYPE_ID(N'ingest.AppPoolStatusV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[AppPoolStatusV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [name] nvarchar(200) NOT NULL,
    [state] nvarchar(30) NOT NULL,
    [process_id] int NULL,
    [last_recycle_utc] datetime2 NULL,
    [unplanned_recycle_count24h] int NOT NULL
)');
GO

IF TYPE_ID(N'ingest.ServiceStatusV1') IS NULL
EXEC(N'CREATE TYPE [ingest].[ServiceStatusV1] AS TABLE
(
    [collect_time] datetime2 NOT NULL,
    [service_name] nvarchar(200) NOT NULL,
    [display_name] nvarchar(300) NULL,
    [status] nvarchar(30) NOT NULL
)');
GO

CREATE OR ALTER PROCEDURE [ingest].[usp_ingest_monitoring_batch_v1]
    @batch_id nvarchar(100),
    @agent_id nvarchar(100),
    @iis_raw [ingest].[IisRequestRawV1] READONLY,
    @request_summary [ingest].[Request5minSummaryV1] READONLY,
    @user_activity [ingest].[IisUserActivityV1] READONLY,
    @uls_raw [ingest].[UlsLogRawV1] READONLY,
    @event_raw [ingest].[EventLogRawV1] READONLY,
    @server_perf [ingest].[ServerPerfV1] READONLY,
    @app_pool [ingest].[AppPoolStatusV1] READONLY,
    @service_status [ingest].[ServiceStatusV1] READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @principal_name nvarchar(256) = ORIGINAL_LOGIN();
    DECLARE @bound_agent_id nvarchar(100);
    DECLARE @server_id bigint;
    DECLARE @environment_id bigint;

    SELECT
        @bound_agent_id = p.[agent_id],
        @server_id = p.[server_node_id],
        @environment_id = s.[environment_id]
    FROM [dbo].[agent_sql_principal] p
    INNER JOIN [dbo].[server_node] s ON s.[id] = p.[server_node_id]
    WHERE p.[principal_name] = @principal_name
      AND p.[agent_id] = @agent_id
      AND p.[enabled] = 1
      AND s.[agent_id] = p.[agent_id];

    IF @server_id IS NULL
        THROW 51060, N'当前 SQL 登录未绑定到有效 Monitoring Agent/ServerNode', 1;
    IF @bound_agent_id <> @agent_id
        THROW 51061, N'批次 AgentId 与 SQL 登录授权身份不一致', 1;
    IF NULLIF(LTRIM(RTRIM(@batch_id)), N'') IS NULL OR LEN(@batch_id) > 100
        THROW 51070, N'batch_id 为空或超出 100 字符', 1;

    DECLARE @record_count_big bigint =
        (SELECT COUNT_BIG(*) FROM @iis_raw)
        + (SELECT COUNT_BIG(*) FROM @request_summary)
        + (SELECT COUNT_BIG(*) FROM @user_activity)
        + (SELECT COUNT_BIG(*) FROM @uls_raw)
        + (SELECT COUNT_BIG(*) FROM @event_raw)
        + (SELECT COUNT_BIG(*) FROM @server_perf)
        + (SELECT COUNT_BIG(*) FROM @app_pool)
        + (SELECT COUNT_BIG(*) FROM @service_status);
    -- 这是单事务/内存安全边界，不是每秒或总吞吐上限；Agent 会无等待连续提交后续批次。
    IF @record_count_big > 100000
        THROW 51071, N'单批记录超过 100000 条安全边界', 1;
    IF EXISTS (SELECT 1 FROM @iis_raw WHERE [line_key] = N'' OR [bytes_sent] < 0 OR [bytes_received] < 0 OR [time_taken_ms] < 0)
        THROW 51072, N'IIS 批次包含无效行', 1;
    IF EXISTS (SELECT 1 FROM @request_summary WHERE [request_count] < 0 OR [error4xx_count] < 0 OR [error5xx_count] < 0 OR [bytes_sent] < 0)
        THROW 51072, N'IIS 汇总批次包含负数', 1;
    IF EXISTS (SELECT 1 FROM @user_activity WHERE [request_count] < 0 OR [failure_count] < 0 OR [bytes_sent] < 0 OR [bytes_received] < 0)
        THROW 51072, N'用户活动批次包含负数', 1;
    IF EXISTS (SELECT 1 FROM @uls_raw WHERE [line_key] = N'' OR [occurrence_count] < 1)
        THROW 51072, N'ULS 批次包含无效行', 1;
    IF EXISTS (SELECT 1 FROM @event_raw WHERE [line_key] = N'')
        THROW 51072, N'EventLog 批次包含无效行', 1;

    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @lock_result int;
        DECLARE @lock_resource nvarchar(255) = N'MonitoringIngest:' + @bound_agent_id;
        EXEC @lock_result = sys.sp_getapplock
            @Resource = @lock_resource,
            @LockMode = N'Exclusive',
            @LockOwner = N'Transaction',
            @LockTimeout = 5000;
        IF @lock_result < 0
            THROW 51080, N'无法获得 Agent 入库事务锁，请稍后重试', 1;

        IF EXISTS (SELECT 1 FROM [dbo].[ingest_batch] WITH (UPDLOCK, HOLDLOCK) WHERE [batch_id] = @batch_id)
        BEGIN
            COMMIT TRANSACTION;
            RETURN;
        END

        ;WITH ranked AS
        (
            SELECT *, ROW_NUMBER() OVER (PARTITION BY [line_key] ORDER BY [request_time], [uri_stem]) AS rn
            FROM @iis_raw
        )
        INSERT INTO [dbo].[iis_request_raw]
        (
            [server_id], [request_time], [cs_host], [cs_method], [uri_stem], [uri_query], [username], [client_ip],
            [user_agent], [referer], [action], [status_code], [sub_status], [win32status], [bytes_sent],
            [bytes_received], [time_taken_ms], [request_type], [site_collection_id], [line_key], [is_anomaly]
        )
        SELECT
            @server_id, r.[request_time], r.[cs_host], r.[cs_method], r.[uri_stem], r.[uri_query], r.[username], r.[client_ip],
            r.[user_agent], r.[referer], r.[action], r.[status_code], r.[sub_status], r.[win32_status], r.[bytes_sent],
            r.[bytes_received], r.[time_taken_ms], r.[request_type], r.[site_collection_id], r.[line_key],
            CASE WHEN r.[status_code] >= 500
                       OR (r.[status_code] >= 400 AND r.[status_code] <> 401)
                       OR r.[time_taken_ms] >= 2000
                       OR r.[action] IN (N'Download',N'Upload',N'Delete',N'Lock',N'MoveCopy',N'CsomCall',N'ProjectServerOp',N'ApiWrite')
                 THEN 1 ELSE 0 END
        FROM ranked r
        WHERE r.rn = 1
          AND NOT EXISTS (SELECT 1 FROM [dbo].[iis_request_raw] t WITH (UPDLOCK, HOLDLOCK) WHERE t.[line_key] = r.[line_key]);

        INSERT INTO [dbo].[dirty_aggregation_window]([bucket_start], [marked_at], [processed])
        SELECT DISTINCT
            DATEADD(minute, (DATEDIFF(minute, CONVERT(datetime2, '20000101', 112), r.[request_time]) / 5) * 5,
                    CONVERT(datetime2, '20000101', 112)),
            SYSUTCDATETIME(), 0
        FROM @iis_raw r
        WHERE NOT EXISTS
        (
            SELECT 1 FROM [dbo].[dirty_aggregation_window] d
            WHERE d.[processed] = 0
              AND d.[bucket_start] = DATEADD(minute,
                    (DATEDIFF(minute, CONVERT(datetime2, '20000101', 112), r.[request_time]) / 5) * 5,
                    CONVERT(datetime2, '20000101', 112))
        );

        DECLARE @summary_agg TABLE
        (
            [bucket_start] datetime2 NOT NULL,
            [web_application_id] bigint NULL,
            [site_collection_id] bigint NULL,
            [request_type] nvarchar(50) NOT NULL,
            [request_count] bigint NOT NULL,
            [error4xx_count] bigint NOT NULL,
            [error5xx_count] bigint NOT NULL,
            [status503_count] bigint NOT NULL,
            [avg_ms] decimal(10,2) NOT NULL,
            [p95_ms] int NOT NULL,
            [p99_ms] int NOT NULL,
            [max_ms] int NOT NULL,
            [bytes_sent] bigint NOT NULL,
            [unique_user_count] int NOT NULL,
            [percentile_quality] nvarchar(20) NOT NULL
        );

        INSERT INTO @summary_agg
        SELECT
            [bucket_start], [web_application_id], [site_collection_id], [request_type],
            SUM([request_count]), SUM([error4xx_count]), SUM([error5xx_count]), SUM([status503_count]),
            CAST(CASE WHEN SUM([request_count]) = 0 THEN 0
                      ELSE SUM(CAST([avg_ms] AS decimal(38,6)) * [request_count]) / SUM([request_count]) END AS decimal(10,2)),
            MAX([p95_ms]), MAX([p99_ms]), MAX([max_ms]), SUM([bytes_sent]), SUM([unique_user_count]),
            CASE WHEN COUNT_BIG(*) > 1 THEN N'Approximate' ELSE MAX([percentile_quality]) END
        FROM @request_summary
        GROUP BY [bucket_start], [web_application_id], [site_collection_id], [request_type];

        UPDATE t
        SET
            [avg_ms] = CAST(CASE WHEN t.[request_count] + s.[request_count] = 0 THEN 0
                                 ELSE (CAST(t.[avg_ms] AS decimal(38,6)) * t.[request_count]
                                       + CAST(s.[avg_ms] AS decimal(38,6)) * s.[request_count])
                                      / (t.[request_count] + s.[request_count]) END AS decimal(10,2)),
            [request_count] = t.[request_count] + s.[request_count],
            [error4xx_count] = t.[error4xx_count] + s.[error4xx_count],
            [error5xx_count] = t.[error5xx_count] + s.[error5xx_count],
            [status503count] = t.[status503count] + s.[status503_count],
            [p95ms] = CASE WHEN t.[p95ms] > s.[p95_ms] THEN t.[p95ms] ELSE s.[p95_ms] END,
            [p99ms] = CASE WHEN t.[p99ms] > s.[p99_ms] THEN t.[p99ms] ELSE s.[p99_ms] END,
            [max_ms] = CASE WHEN t.[max_ms] > s.[max_ms] THEN t.[max_ms] ELSE s.[max_ms] END,
            [bytes_sent] = t.[bytes_sent] + s.[bytes_sent],
            [unique_user_count] = t.[unique_user_count] + s.[unique_user_count],
            [percentile_quality] = CASE WHEN t.[request_count] > 0 AND s.[request_count] > 0 THEN N'Approximate' ELSE s.[percentile_quality] END,
            [environment_id] = COALESCE(t.[environment_id], @environment_id)
        FROM [dbo].[request_5min_summary] t WITH (UPDLOCK, HOLDLOCK)
        INNER JOIN @summary_agg s
            ON t.[server_id] = @server_id
           AND t.[bucket_start] = s.[bucket_start]
           AND ISNULL(t.[web_application_id], -1) = ISNULL(s.[web_application_id], -1)
           AND ISNULL(t.[site_collection_id], -1) = ISNULL(s.[site_collection_id], -1)
           AND t.[request_type] = s.[request_type];

        INSERT INTO [dbo].[request_5min_summary]
        (
            [bucket_start], [environment_id], [server_id], [web_application_id], [site_collection_id], [request_type],
            [request_count], [error4xx_count], [error5xx_count], [status503count], [avg_ms], [p95ms], [p99ms],
            [max_ms], [bytes_sent], [unique_user_count], [percentile_quality]
        )
        SELECT
            s.[bucket_start], @environment_id, @server_id, s.[web_application_id], s.[site_collection_id], s.[request_type],
            s.[request_count], s.[error4xx_count], s.[error5xx_count], s.[status503_count], s.[avg_ms], s.[p95_ms], s.[p99_ms],
            s.[max_ms], s.[bytes_sent], s.[unique_user_count], s.[percentile_quality]
        FROM @summary_agg s
        WHERE NOT EXISTS
        (
            SELECT 1 FROM [dbo].[request_5min_summary] t WITH (UPDLOCK, HOLDLOCK)
            WHERE t.[server_id] = @server_id
              AND t.[bucket_start] = s.[bucket_start]
              AND ISNULL(t.[web_application_id], -1) = ISNULL(s.[web_application_id], -1)
              AND ISNULL(t.[site_collection_id], -1) = ISNULL(s.[site_collection_id], -1)
              AND t.[request_type] = s.[request_type]
        );

        DECLARE @user_agg TABLE
        (
            [group_key] nvarchar(64) NOT NULL PRIMARY KEY,
            [bucket_start] datetime2 NOT NULL,
            [web_application_id] bigint NULL,
            [site_collection_id] bigint NULL,
            [username] nvarchar(256) NOT NULL,
            [client_ip] nvarchar(100) NOT NULL,
            [client_family] nvarchar(50) NOT NULL,
            [client_confidence] nvarchar(20) NOT NULL,
            [action_group] nvarchar(50) NOT NULL,
            [is_web_dav] bit NOT NULL,
            [is_automation] bit NOT NULL,
            [request_count] bigint NOT NULL,
            [success_count] bigint NOT NULL,
            [failure_count] bigint NOT NULL,
            [error4xx_count] bigint NOT NULL,
            [error5xx_count] bigint NOT NULL,
            [web_dav_operation_count] bigint NOT NULL,
            [write_operation_count] bigint NOT NULL,
            [distinct_uri_count] int NOT NULL,
            [bytes_sent] bigint NOT NULL,
            [bytes_received] bigint NOT NULL,
            [first_seen_utc] datetime2 NOT NULL,
            [last_seen_utc] datetime2 NOT NULL,
            [sample_uri] nvarchar(2000) NULL,
            [sample_user_agent] nvarchar(1000) NULL
        );

        INSERT INTO @user_agg
        SELECT
            [group_key], MIN([bucket_start]), MIN([web_application_id]), MIN([site_collection_id]),
            MIN([username]), MIN([client_ip]), MIN([client_family]), MIN([client_confidence]), MIN([action_group]),
            CONVERT(bit, MAX(CONVERT(tinyint, [is_web_dav]))), CONVERT(bit, MAX(CONVERT(tinyint, [is_automation]))),
            SUM([request_count]), SUM([success_count]), SUM([failure_count]), SUM([error4xx_count]), SUM([error5xx_count]),
            SUM([web_dav_operation_count]), SUM([write_operation_count]), SUM([distinct_uri_count]),
            SUM([bytes_sent]), SUM([bytes_received]), MIN([first_seen_utc]), MAX([last_seen_utc]),
            MAX([sample_uri]), MAX([sample_user_agent])
        FROM @user_activity
        GROUP BY [group_key];

        UPDATE t
        SET
            [request_count] = t.[request_count] + s.[request_count],
            [success_count] = t.[success_count] + s.[success_count],
            [failure_count] = t.[failure_count] + s.[failure_count],
            [error4xx_count] = t.[error4xx_count] + s.[error4xx_count],
            [error5xx_count] = t.[error5xx_count] + s.[error5xx_count],
            [web_dav_operation_count] = t.[web_dav_operation_count] + s.[web_dav_operation_count],
            [write_operation_count] = t.[write_operation_count] + s.[write_operation_count],
            [distinct_uri_count] = t.[distinct_uri_count] + s.[distinct_uri_count],
            [bytes_sent] = t.[bytes_sent] + s.[bytes_sent],
            [bytes_received] = t.[bytes_received] + s.[bytes_received],
            [first_seen_utc] = CASE WHEN t.[first_seen_utc] < s.[first_seen_utc] THEN t.[first_seen_utc] ELSE s.[first_seen_utc] END,
            [last_seen_utc] = CASE WHEN t.[last_seen_utc] > s.[last_seen_utc] THEN t.[last_seen_utc] ELSE s.[last_seen_utc] END,
            [sample_uri] = COALESCE(t.[sample_uri], s.[sample_uri]),
            [sample_user_agent] = COALESCE(t.[sample_user_agent], s.[sample_user_agent]),
            [environment_id] = COALESCE(t.[environment_id], @environment_id)
        FROM [dbo].[iis_user_activity_5min] t WITH (UPDLOCK, HOLDLOCK)
        INNER JOIN @user_agg s ON t.[group_key] = s.[group_key] AND t.[server_id] = @server_id;

        INSERT INTO [dbo].[iis_user_activity_5min]
        (
            [group_key], [bucket_start], [environment_id], [server_id], [web_application_id], [site_collection_id],
            [username], [client_ip], [client_family], [client_confidence], [action_group], [is_web_dav], [is_automation],
            [request_count], [success_count], [failure_count], [error4xx_count], [error5xx_count],
            [web_dav_operation_count], [write_operation_count], [distinct_uri_count], [bytes_sent], [bytes_received],
            [first_seen_utc], [last_seen_utc], [sample_uri], [sample_user_agent]
        )
        SELECT
            s.[group_key], s.[bucket_start], @environment_id, @server_id, s.[web_application_id], s.[site_collection_id],
            s.[username], s.[client_ip], s.[client_family], s.[client_confidence], s.[action_group], s.[is_web_dav], s.[is_automation],
            s.[request_count], s.[success_count], s.[failure_count], s.[error4xx_count], s.[error5xx_count],
            s.[web_dav_operation_count], s.[write_operation_count], s.[distinct_uri_count], s.[bytes_sent], s.[bytes_received],
            s.[first_seen_utc], s.[last_seen_utc], s.[sample_uri], s.[sample_user_agent]
        FROM @user_agg s
        WHERE NOT EXISTS
        (
            SELECT 1 FROM [dbo].[iis_user_activity_5min] t WITH (UPDLOCK, HOLDLOCK)
            WHERE t.[group_key] = s.[group_key]
        );

        ;WITH ranked AS
        (
            SELECT *, ROW_NUMBER() OVER (PARTITION BY [line_key] ORDER BY [timestamp]) AS rn
            FROM @uls_raw
        )
        INSERT INTO [dbo].[uls_log_raw]
        (
            [server_id], [timestamp], [process], [product], [category], [level], [correlation_id],
            [message], [server_name], [occurrence_count], [line_key]
        )
        SELECT @server_id, r.[timestamp], r.[process], r.[product], r.[category], r.[level], r.[correlation_id],
               r.[message], r.[server_name], r.[occurrence_count], r.[line_key]
        FROM ranked r
        WHERE r.rn = 1
          AND NOT EXISTS (SELECT 1 FROM [dbo].[uls_log_raw] t WITH (UPDLOCK, HOLDLOCK) WHERE t.[line_key] = r.[line_key]);

        ;WITH ranked AS
        (
            SELECT *, ROW_NUMBER() OVER (PARTITION BY [line_key] ORDER BY [time_created]) AS rn
            FROM @event_raw
        )
        INSERT INTO [dbo].[event_log_raw]
        (
            [server_id], [time_created], [log_name], [event_id], [provider], [level], [machine_name],
            [message], [correlation_activity_id], [line_key]
        )
        SELECT @server_id, r.[time_created], r.[log_name], r.[event_id], r.[provider], r.[level], r.[machine_name],
               r.[message], r.[correlation_activity_id], r.[line_key]
        FROM ranked r
        WHERE r.rn = 1
          AND NOT EXISTS (SELECT 1 FROM [dbo].[event_log_raw] t WITH (UPDLOCK, HOLDLOCK) WHERE t.[line_key] = r.[line_key]);

        INSERT INTO [dbo].[server_perf_1min]
        (
            [collect_time], [server_id], [cpu_percent], [processor_queue_length], [memory_available_mb],
            [memory_available_percent], [disk_free_percent_min], [iis_current_connections],
            [aspnet_requests_queued], [aspnet_request_wait_time_ms]
        )
        SELECT [collect_time], @server_id, [cpu_percent], [processor_queue_length], [memory_available_mb],
               [memory_available_percent], [disk_free_percent_min], [iis_current_connections],
               [aspnet_requests_queued], [aspnet_request_wait_time_ms]
        FROM @server_perf;

        INSERT INTO [dbo].[app_pool_status]
        (
            [server_id], [collect_time], [name], [state], [process_id], [last_recycle_utc], [unplanned_recycle_count24h]
        )
        SELECT @server_id, [collect_time], [name], [state], [process_id], [last_recycle_utc], [unplanned_recycle_count24h]
        FROM @app_pool;

        INSERT INTO [dbo].[windows_service_status]
        (
            [server_id], [collect_time], [service_name], [display_name], [status]
        )
        SELECT @server_id, [collect_time], [service_name], [display_name], [status]
        FROM @service_status;

        INSERT INTO [dbo].[ingest_batch]([batch_id], [agent_id], [received_at], [record_count])
        VALUES (@batch_id, @bound_agent_id, SYSUTCDATETIME(), CONVERT(int, @record_count_big));

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

IF DATABASE_PRINCIPAL_ID(N'monitoring_agent_ingest') IS NULL
    CREATE ROLE [monitoring_agent_ingest] AUTHORIZATION [dbo];
GO

GRANT EXECUTE ON OBJECT::[ingest].[usp_ingest_monitoring_batch_v1] TO [monitoring_agent_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[IisRequestRawV1] TO [monitoring_agent_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[Request5minSummaryV1] TO [monitoring_agent_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[IisUserActivityV1] TO [monitoring_agent_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[UlsLogRawV1] TO [monitoring_agent_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[EventLogRawV1] TO [monitoring_agent_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[ServerPerfV1] TO [monitoring_agent_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[AppPoolStatusV1] TO [monitoring_agent_ingest];
GRANT EXECUTE, REFERENCES ON TYPE::[ingest].[ServiceStatusV1] TO [monitoring_agent_ingest];
GO
