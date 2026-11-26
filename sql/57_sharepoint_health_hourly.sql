-- 57_sharepoint_health_hourly.sql
-- SharePoint 平台健康小时快照（EventLog/ULS/服务/应用池派生）。
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.sharepoint_health_hourly', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.sharepoint_health_hourly
    (
        id                                  bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_sharepoint_health_hourly PRIMARY KEY,
        bucket_start                        datetime2 NOT NULL,
        server_id                           bigint NOT NULL,
        health_analyzer_critical_count      int NOT NULL,
        health_analyzer_warning_count       int NOT NULL,
        timer_job_failure_count             int NOT NULL,
        search_error_count                  int NOT NULL,
        uls_unexpected_count                int NOT NULL,
        app_pool_unplanned_recycle_count    int NOT NULL,
        wfe_service_healthy                 bit NULL,
        search_service_healthy              bit NULL,
        distributed_cache_healthy           bit NULL,
        status                              nvarchar(20) NOT NULL,
        reason                              nvarchar(500) NULL
    );
END
GO

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'ux_sharepoint_health_bucket_server'
      AND object_id = OBJECT_ID(N'dbo.sharepoint_health_hourly')
)
    CREATE UNIQUE INDEX ux_sharepoint_health_bucket_server
        ON dbo.sharepoint_health_hourly(bucket_start, server_id);
GO
