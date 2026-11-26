-- 60_sharepoint_health_snapshot.sql
-- Farm-side OM platform health snapshots (Health Analyzer reports, timer history, service instances).
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.sharepoint_health_snapshot', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.sharepoint_health_snapshot
    (
        id                              bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_sharepoint_health_snapshot PRIMARY KEY,
        collector_id                    nvarchar(100) NOT NULL,
        machine_name                    nvarchar(200) NOT NULL,
        farm_id                         nvarchar(100) NULL,
        server_node_id                  bigint NULL,
        collected_at_utc                datetime2 NOT NULL,
        health_analyzer_critical_count  int NULL,
        health_analyzer_warning_count   int NULL,
        health_analyzer_success_count   int NULL,
        timer_job_failure_count         int NULL,
        timer_job_succeeded_count       int NULL,
        timer_job_history_count         int NULL,
        wfe_service_healthy             bit NULL,
        search_service_healthy          bit NULL,
        distributed_cache_healthy       bit NULL,
        search_service_status           nvarchar(30) NULL,
        distributed_cache_status        nvarchar(30) NULL,
        reasons                         nvarchar(2000) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ux_sharepoint_health_snapshot_collector_time'
               AND object_id=OBJECT_ID(N'dbo.sharepoint_health_snapshot'))
    CREATE UNIQUE INDEX ux_sharepoint_health_snapshot_collector_time
        ON dbo.sharepoint_health_snapshot(collector_id, collected_at_utc);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_sharepoint_health_snapshot_machine_time'
               AND object_id=OBJECT_ID(N'dbo.sharepoint_health_snapshot'))
    CREATE INDEX ix_sharepoint_health_snapshot_machine_time
        ON dbo.sharepoint_health_snapshot(machine_name, collected_at_utc);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_sharepoint_health_snapshot_node_time'
               AND object_id=OBJECT_ID(N'dbo.sharepoint_health_snapshot'))
    CREATE INDEX ix_sharepoint_health_snapshot_node_time
        ON dbo.sharepoint_health_snapshot(server_node_id, collected_at_utc);
GO
