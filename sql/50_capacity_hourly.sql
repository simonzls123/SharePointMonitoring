-- 50_capacity_hourly.sql
-- 容量监控：性能小时表 + 请求/用户容量小时表（幂等、只增）
SET XACT_ABORT ON;
GO

IF OBJECT_ID('dbo.server_perf_hourly','U') IS NULL
BEGIN
    CREATE TABLE dbo.server_perf_hourly
    (
        id                              bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_server_perf_hourly PRIMARY KEY,
        bucket_start                    datetime2 NOT NULL,
        server_id                       bigint NOT NULL,
        sample_count                    int NOT NULL,
        cpu_avg                         decimal(10,2) NOT NULL,
        cpu_p95                         decimal(10,2) NOT NULL,
        cpu_max                         decimal(10,2) NOT NULL,
        processor_queue_avg             decimal(10,2) NOT NULL,
        processor_queue_p95             decimal(10,2) NOT NULL,
        memory_available_min_mb         bigint NOT NULL,
        memory_available_avg_percent    decimal(10,2) NOT NULL,
        disk_free_min_percent           decimal(10,2) NOT NULL,
        iis_connections_avg             int NOT NULL,
        iis_connections_peak            int NOT NULL,
        aspnet_requests_queued_p95      int NOT NULL,
        aspnet_request_wait_ms_p95      int NOT NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'ux_server_perf_hourly_bucket_server'
      AND object_id = OBJECT_ID('dbo.server_perf_hourly')
)
    CREATE UNIQUE INDEX ux_server_perf_hourly_bucket_server
        ON dbo.server_perf_hourly(bucket_start, server_id);
GO

IF OBJECT_ID('dbo.capacity_hourly','U') IS NULL
BEGIN
    CREATE TABLE dbo.capacity_hourly
    (
        id                          bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_capacity_hourly PRIMARY KEY,
        bucket_start                datetime2 NOT NULL,
        server_id                   bigint NOT NULL,
        active_user_count           int NOT NULL,
        peak_active_users_5m       int NOT NULL,
        request_count               bigint NOT NULL,
        dynamic_request_count      bigint NOT NULL,
        peak_rps                    decimal(18,3) NOT NULL,
        average_rps                 decimal(18,3) NOT NULL,
        p95_ms                      int NOT NULL,
        p99_ms                      int NOT NULL,
        error4xx_count              bigint NOT NULL,
        error5xx_count              bigint NOT NULL,
        status503count              bigint NOT NULL,
        bytes_sent                  bigint NOT NULL,
        bytes_received              bigint NOT NULL,
        webdav_operation_count      bigint NOT NULL,
        automation_request_count    bigint NOT NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'ux_capacity_hourly_bucket_server'
      AND object_id = OBJECT_ID('dbo.capacity_hourly')
)
    CREATE UNIQUE INDEX ux_capacity_hourly_bucket_server
        ON dbo.capacity_hourly(bucket_start, server_id);
GO
