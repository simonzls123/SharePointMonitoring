-- 53_wfe_advanced_perf.sql
-- WFE 容量采集增强：主机磁盘/NIC/ASP.NET/GC + 每个 w3wp 进程。
-- 独立 TVP/存储过程，避免重写现网 Agent 主批次协议；同一 collect_time 幂等。
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.server_perf_detail_1min', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.server_perf_detail_1min
    (
        id                              bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_server_perf_detail_1min PRIMARY KEY,
        collect_time                    datetime2 NOT NULL,
        server_id                       bigint NOT NULL,
        disk_read_latency_ms            decimal(10,2) NULL,
        disk_write_latency_ms           decimal(10,2) NULL,
        disk_read_iops                  decimal(10,2) NULL,
        disk_write_iops                 decimal(10,2) NULL,
        disk_queue_length               decimal(10,2) NULL,
        nic_rx_bytes_per_sec            decimal(18,2) NULL,
        nic_tx_bytes_per_sec            decimal(18,2) NULL,
        nic_utilization_percent         decimal(10,2) NULL,
        aspnet_requests_per_sec         decimal(10,2) NULL,
        aspnet_requests_executing       decimal(10,2) NULL,
        aspnet_requests_rejected_delta  bigint NULL,
        gc_time_percent                 decimal(10,2) NULL,
        pages_per_sec                   decimal(10,2) NULL,
        page_faults_per_sec             decimal(10,2) NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'ux_server_perf_detail_bucket_server'
      AND object_id = OBJECT_ID(N'dbo.server_perf_detail_1min')
)
    CREATE UNIQUE INDEX ux_server_perf_detail_bucket_server
        ON dbo.server_perf_detail_1min(collect_time, server_id);
GO

IF OBJECT_ID(N'dbo.w3wp_process_1min', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.w3wp_process_1min
    (
        id                  bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_w3wp_process_1min PRIMARY KEY,
        collect_time        datetime2 NOT NULL,
        server_id           bigint NOT NULL,
        app_pool_name       nvarchar(200) NOT NULL,
        process_id          int NULL,
        process_instance    nvarchar(100) NOT NULL,
        cpu_percent         decimal(10,2) NULL,
        private_bytes       bigint NULL,
        working_set_bytes   bigint NULL,
        thread_count        int NULL,
        handle_count        int NULL,
        gc_time_percent     decimal(10,2) NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'ux_w3wp_process_bucket_server_instance'
      AND object_id = OBJECT_ID(N'dbo.w3wp_process_1min')
)
    CREATE UNIQUE INDEX ux_w3wp_process_bucket_server_instance
        ON dbo.w3wp_process_1min(collect_time, server_id, process_instance);
GO

IF OBJECT_ID(N'dbo.server_perf_hourly', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'disk_read_latency_ms_p95') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD disk_read_latency_ms_p95 decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'disk_write_latency_ms_p95') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD disk_write_latency_ms_p95 decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'disk_read_iops_avg') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD disk_read_iops_avg decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'disk_write_iops_avg') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD disk_write_iops_avg decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'nic_utilization_percent_p95') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD nic_utilization_percent_p95 decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'aspnet_requests_per_sec_avg') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD aspnet_requests_per_sec_avg decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'aspnet_requests_executing_p95') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD aspnet_requests_executing_p95 decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'aspnet_requests_rejected_total') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD aspnet_requests_rejected_total bigint NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'gc_time_percent_p95') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD gc_time_percent_p95 decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'pages_per_sec_avg') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD pages_per_sec_avg decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'w3wp_cpu_percent_p95') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD w3wp_cpu_percent_p95 decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'w3wp_private_bytes_max') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD w3wp_private_bytes_max bigint NULL;
    IF COL_LENGTH(N'dbo.server_perf_hourly', N'w3wp_threads_max') IS NULL
        ALTER TABLE dbo.server_perf_hourly ADD w3wp_threads_max int NULL;
END
GO

IF OBJECT_ID(N'ingest.usp_ingest_server_perf_advanced_v1', N'P') IS NOT NULL
    DROP PROCEDURE ingest.usp_ingest_server_perf_advanced_v1;
GO

IF TYPE_ID(N'ingest.ServerPerfDetailV1') IS NOT NULL
    DROP TYPE ingest.ServerPerfDetailV1;
GO

IF TYPE_ID(N'ingest.W3wpProcessV1') IS NOT NULL
    DROP TYPE ingest.W3wpProcessV1;
GO

CREATE TYPE ingest.ServerPerfDetailV1 AS TABLE
(
    collect_time                    datetime2 NOT NULL,
    disk_read_latency_ms            decimal(10,2) NULL,
    disk_write_latency_ms           decimal(10,2) NULL,
    disk_read_iops                  decimal(10,2) NULL,
    disk_write_iops                 decimal(10,2) NULL,
    disk_queue_length               decimal(10,2) NULL,
    nic_rx_bytes_per_sec            decimal(18,2) NULL,
    nic_tx_bytes_per_sec            decimal(18,2) NULL,
    nic_utilization_percent         decimal(10,2) NULL,
    aspnet_requests_per_sec         decimal(10,2) NULL,
    aspnet_requests_executing       decimal(10,2) NULL,
    aspnet_requests_rejected_delta  bigint NULL,
    gc_time_percent                 decimal(10,2) NULL,
    pages_per_sec                   decimal(10,2) NULL,
    page_faults_per_sec             decimal(10,2) NULL
);
GO

CREATE TYPE ingest.W3wpProcessV1 AS TABLE
(
    collect_time        datetime2 NOT NULL,
    app_pool_name       nvarchar(200) NOT NULL,
    process_id          int NULL,
    process_instance    nvarchar(100) NOT NULL,
    cpu_percent         decimal(10,2) NULL,
    private_bytes       bigint NULL,
    working_set_bytes   bigint NULL,
    thread_count        int NULL,
    handle_count        int NULL,
    gc_time_percent     decimal(10,2) NULL
);
GO

CREATE PROCEDURE ingest.usp_ingest_server_perf_advanced_v1
    @batch_id nvarchar(100),
    @agent_id nvarchar(100),
    @server_perf_detail ingest.ServerPerfDetailV1 READONLY,
    @w3wp_process ingest.W3wpProcessV1 READONLY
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
        THROW 51190, N'当前 SQL 登录未绑定到有效 Monitoring Agent/ServerNode', 1;
    IF @bound_agent_id <> @agent_id
        THROW 51191, N'批次 AgentId 与 SQL 登录授权身份不一致', 1;
    IF NULLIF(LTRIM(RTRIM(@batch_id)), N'') IS NULL OR LEN(@batch_id) > 100
        THROW 51192, N'batch_id 为空或超出 100 字符', 1;
    IF EXISTS (SELECT 1 FROM @server_perf_detail WHERE collect_time IS NULL)
        THROW 51193, N'高级性能批次缺少 collect_time', 1;
    IF EXISTS (SELECT 1 FROM @w3wp_process WHERE collect_time IS NULL OR process_instance = N'')
        THROW 51194, N'w3wp 批次包含无效行', 1;

    BEGIN TRY
        BEGIN TRANSACTION;

        ;WITH detail AS
        (
            SELECT TOP (1) *
            FROM @server_perf_detail
            ORDER BY collect_time DESC
        )
        INSERT INTO dbo.server_perf_detail_1min
        (
            collect_time, server_id, disk_read_latency_ms, disk_write_latency_ms,
            disk_read_iops, disk_write_iops, disk_queue_length,
            nic_rx_bytes_per_sec, nic_tx_bytes_per_sec, nic_utilization_percent,
            aspnet_requests_per_sec, aspnet_requests_executing, aspnet_requests_rejected_delta,
            gc_time_percent, pages_per_sec, page_faults_per_sec
        )
        SELECT
            d.collect_time, @server_id, d.disk_read_latency_ms, d.disk_write_latency_ms,
            d.disk_read_iops, d.disk_write_iops, d.disk_queue_length,
            d.nic_rx_bytes_per_sec, d.nic_tx_bytes_per_sec, d.nic_utilization_percent,
            d.aspnet_requests_per_sec, d.aspnet_requests_executing, d.aspnet_requests_rejected_delta,
            d.gc_time_percent, d.pages_per_sec, d.page_faults_per_sec
        FROM detail d
        WHERE NOT EXISTS
        (
            SELECT 1 FROM dbo.server_perf_detail_1min t WITH (UPDLOCK, HOLDLOCK)
            WHERE t.server_id = @server_id AND t.collect_time = d.collect_time
        );

        ;WITH ranked AS
        (
            SELECT *, ROW_NUMBER() OVER
                (PARTITION BY collect_time, process_instance ORDER BY process_id DESC) AS rn
            FROM @w3wp_process
        )
        INSERT INTO dbo.w3wp_process_1min
        (
            collect_time, server_id, app_pool_name, process_id, process_instance,
            cpu_percent, private_bytes, working_set_bytes, thread_count, handle_count, gc_time_percent
        )
        SELECT
            r.collect_time, @server_id, r.app_pool_name, r.process_id, r.process_instance,
            r.cpu_percent, r.private_bytes, r.working_set_bytes, r.thread_count, r.handle_count, r.gc_time_percent
        FROM ranked r
        WHERE r.rn = 1
          AND NOT EXISTS
          (
              SELECT 1 FROM dbo.w3wp_process_1min t WITH (UPDLOCK, HOLDLOCK)
              WHERE t.server_id = @server_id
                AND t.collect_time = r.collect_time
                AND t.process_instance = r.process_instance
          );

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

IF DATABASE_PRINCIPAL_ID(N'monitoring_agent_ingest') IS NULL
    CREATE ROLE monitoring_agent_ingest AUTHORIZATION dbo;
GO

GRANT EXECUTE ON OBJECT::ingest.usp_ingest_server_perf_advanced_v1 TO monitoring_agent_ingest;
GRANT EXECUTE, REFERENCES ON TYPE::ingest.ServerPerfDetailV1 TO monitoring_agent_ingest;
GRANT EXECUTE, REFERENCES ON TYPE::ingest.W3wpProcessV1 TO monitoring_agent_ingest;
GO
