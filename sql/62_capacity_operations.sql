-- 62_capacity_operations.sql
-- 容量治理闭环：变更时间线、合成事务探针、浏览器延迟、Health Analyzer 明细和服务状态。
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.capacity_change_event', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.capacity_change_event
    (
        id                  bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_capacity_change_event PRIMARY KEY,
        occurred_utc        datetime2 NOT NULL,
        change_type         nvarchar(30) NOT NULL,
        title               nvarchar(200) NOT NULL,
        description         nvarchar(max) NULL,
        owner               nvarchar(100) NULL,
        external_id         nvarchar(200) NULL,
        source              nvarchar(30) NOT NULL,
        affected_servers    nvarchar(500) NULL,
        environment_id      bigint NULL,
        created_utc         datetime2 NOT NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_capacity_change_event_occurred'
               AND object_id=OBJECT_ID(N'dbo.capacity_change_event'))
    CREATE INDEX ix_capacity_change_event_occurred ON dbo.capacity_change_event(occurred_utc DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_capacity_change_event_env_occurred'
               AND object_id=OBJECT_ID(N'dbo.capacity_change_event'))
    CREATE INDEX ix_capacity_change_event_env_occurred
        ON dbo.capacity_change_event(environment_id, occurred_utc DESC);
GO

IF OBJECT_ID(N'dbo.availability_probe_target', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.availability_probe_target
    (
        id                      bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_availability_probe_target PRIMARY KEY,
        name                    nvarchar(200) NOT NULL,
        url                     nvarchar(1000) NOT NULL,
        probe_kind              nvarchar(30) NOT NULL,
        expected_status_min     int NOT NULL,
        expected_status_max     int NOT NULL,
        timeout_seconds         int NOT NULL,
        interval_minutes        int NOT NULL,
        enabled                 bit NOT NULL,
        created_utc             datetime2 NOT NULL,
        updated_utc             datetime2 NOT NULL,
        notes                   nvarchar(500) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_availability_probe_target_enabled'
               AND object_id=OBJECT_ID(N'dbo.availability_probe_target'))
    CREATE INDEX ix_availability_probe_target_enabled
        ON dbo.availability_probe_target(enabled, updated_utc DESC);
GO

IF OBJECT_ID(N'dbo.availability_probe_result', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.availability_probe_result
    (
        id                  bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_availability_probe_result PRIMARY KEY,
        target_id           bigint NOT NULL,
        started_utc         datetime2 NOT NULL,
        completed_utc       datetime2 NOT NULL,
        success             bit NOT NULL,
        status_code         int NULL,
        dns_ms              int NULL,
        connect_ms          int NULL,
        tls_ms              int NULL,
        ttfb_ms             int NULL,
        download_ms         int NULL,
        total_ms            int NOT NULL,
        bytes_read          int NOT NULL,
        error_code          nvarchar(100) NULL,
        error_message       nvarchar(2000) NULL,
        server_header       nvarchar(200) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_availability_probe_result_target_time'
               AND object_id=OBJECT_ID(N'dbo.availability_probe_result'))
    CREATE INDEX ix_availability_probe_result_target_time
        ON dbo.availability_probe_result(target_id, started_utc DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_availability_probe_result_success_time'
               AND object_id=OBJECT_ID(N'dbo.availability_probe_result'))
    CREATE INDEX ix_availability_probe_result_success_time
        ON dbo.availability_probe_result(success, started_utc DESC);
GO

IF OBJECT_ID(N'dbo.client_latency_observation', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.client_latency_observation
    (
        id                      bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_client_latency_observation PRIMARY KEY,
        target_url              nvarchar(1000) NOT NULL,
        page_name               nvarchar(200) NULL,
        recorded_at_utc         datetime2 NOT NULL,
        browser                 nvarchar(100) NULL,
        device_type             nvarchar(50) NULL,
        dns_ms                  int NULL,
        ttfb_ms                 int NULL,
        download_ms             int NULL,
        dom_content_loaded_ms   int NULL,
        load_ms                 int NULL,
        stable_ms               int NULL,
        status_code             int NULL,
        success                 bit NOT NULL,
        client_user             nvarchar(100) NULL,
        user_agent              nvarchar(1000) NULL,
        error_message           nvarchar(2000) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_client_latency_observation_time'
               AND object_id=OBJECT_ID(N'dbo.client_latency_observation'))
    CREATE INDEX ix_client_latency_observation_time
        ON dbo.client_latency_observation(recorded_at_utc DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_client_latency_observation_url_time'
               AND object_id=OBJECT_ID(N'dbo.client_latency_observation'))
    CREATE INDEX ix_client_latency_observation_url_time
        ON dbo.client_latency_observation(recorded_at_utc DESC);
GO

IF OBJECT_ID(N'dbo.sharepoint_health_finding', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.sharepoint_health_finding
    (
        id              bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_sharepoint_health_finding PRIMARY KEY,
        snapshot_id     bigint NOT NULL,
        title           nvarchar(500) NOT NULL,
        severity        nvarchar(50) NULL,
        category        nvarchar(200) NULL,
        explanation     nvarchar(max) NULL,
        remedy          nvarchar(max) NULL,
        report_status   nvarchar(50) NULL,
        source_url      nvarchar(1000) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_sharepoint_health_finding_snapshot'
               AND object_id=OBJECT_ID(N'dbo.sharepoint_health_finding'))
    CREATE INDEX ix_sharepoint_health_finding_snapshot
        ON dbo.sharepoint_health_finding(snapshot_id, severity);
GO

IF OBJECT_ID(N'dbo.sharepoint_service_status', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.sharepoint_service_status
    (
        id              bigint IDENTITY(1,1) NOT NULL CONSTRAINT pk_sharepoint_service_status PRIMARY KEY,
        snapshot_id     bigint NOT NULL,
        service_name    nvarchar(300) NOT NULL,
        service_type    nvarchar(300) NULL,
        status          nvarchar(50) NULL,
        healthy         bit NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ux_sharepoint_service_status_snapshot_name'
               AND object_id=OBJECT_ID(N'dbo.sharepoint_service_status'))
    CREATE UNIQUE INDEX ux_sharepoint_service_status_snapshot_name
        ON dbo.sharepoint_service_status(snapshot_id, service_name);
GO

IF OBJECT_ID(N'dbo.process_forensics_snapshot', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.process_forensics_snapshot
    (
        id                          bigint IDENTITY(1,1) NOT NULL
            CONSTRAINT pk_process_forensics_snapshot PRIMARY KEY,
        collect_time                datetime2 NOT NULL,
        server_id                   bigint NOT NULL,
        host_cpu_percent            decimal(10,2) NULL,
        trigger_reason              nvarchar(300) NOT NULL,
        process_count               int NOT NULL,
        processes_json              nvarchar(max) NOT NULL,
        primary_process_id          int NULL,
        primary_process_name        nvarchar(300) NULL,
        primary_executable_path     nvarchar(2000) NULL,
        primary_command_line        nvarchar(max) NULL,
        primary_cpu_percent         decimal(10,2) NULL,
        primary_private_bytes       bigint NULL,
        primary_thread_count        int NULL,
        primary_start_utc           datetime2 NULL,
        primary_parent_process_id   int NULL,
        dump_path                   nvarchar(2000) NULL,
        dump_bytes                  bigint NULL,
        dump_status                 nvarchar(100) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_process_forensics_server_time'
               AND object_id=OBJECT_ID(N'dbo.process_forensics_snapshot'))
    CREATE INDEX ix_process_forensics_server_time
        ON dbo.process_forensics_snapshot(server_id, collect_time DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_process_forensics_name_time'
               AND object_id=OBJECT_ID(N'dbo.process_forensics_snapshot'))
    CREATE INDEX ix_process_forensics_name_time
        ON dbo.process_forensics_snapshot(primary_process_name, collect_time DESC);
GO

IF OBJECT_ID(N'dbo.sharepoint_health_snapshot', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.sharepoint_health_snapshot', N'search_crawl_status') IS NULL
        ALTER TABLE dbo.sharepoint_health_snapshot ADD search_crawl_status nvarchar(30) NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_snapshot', N'search_crawl_duration_minutes') IS NULL
        ALTER TABLE dbo.sharepoint_health_snapshot ADD search_crawl_duration_minutes int NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_snapshot', N'search_query_error_count') IS NULL
        ALTER TABLE dbo.sharepoint_health_snapshot ADD search_query_error_count int NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_snapshot', N'search_crawl_error_count') IS NULL
        ALTER TABLE dbo.sharepoint_health_snapshot ADD search_crawl_error_count int NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_snapshot', N'office_online_healthy') IS NULL
        ALTER TABLE dbo.sharepoint_health_snapshot ADD office_online_healthy bit NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_snapshot', N'office_online_status') IS NULL
        ALTER TABLE dbo.sharepoint_health_snapshot ADD office_online_status nvarchar(200) NULL;
END
GO

IF OBJECT_ID(N'dbo.sharepoint_health_hourly', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.sharepoint_health_hourly', N'search_crawl_status') IS NULL
        ALTER TABLE dbo.sharepoint_health_hourly ADD search_crawl_status nvarchar(30) NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_hourly', N'search_crawl_duration_minutes') IS NULL
        ALTER TABLE dbo.sharepoint_health_hourly ADD search_crawl_duration_minutes int NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_hourly', N'search_query_error_count') IS NULL
        ALTER TABLE dbo.sharepoint_health_hourly ADD search_query_error_count int NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_hourly', N'search_crawl_error_count') IS NULL
        ALTER TABLE dbo.sharepoint_health_hourly ADD search_crawl_error_count int NULL;
    IF COL_LENGTH(N'dbo.sharepoint_health_hourly', N'office_online_healthy') IS NULL
        ALTER TABLE dbo.sharepoint_health_hourly ADD office_online_healthy bit NULL;
END
GO

IF OBJECT_ID(N'dbo.load_test_run', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.load_test_run', N'tested_version') IS NULL
        ALTER TABLE dbo.load_test_run ADD tested_version nvarchar(100) NULL;
    IF COL_LENGTH(N'dbo.load_test_run', N'site_url') IS NULL
        ALTER TABLE dbo.load_test_run ADD site_url nvarchar(1000) NULL;
    IF COL_LENGTH(N'dbo.load_test_run', N'content_library') IS NULL
        ALTER TABLE dbo.load_test_run ADD content_library nvarchar(500) NULL;
    IF COL_LENGTH(N'dbo.load_test_run', N'bottleneck') IS NULL
        ALTER TABLE dbo.load_test_run ADD bottleneck nvarchar(200) NULL;
    IF COL_LENGTH(N'dbo.load_test_run', N'conclusion') IS NULL
        ALTER TABLE dbo.load_test_run ADD conclusion nvarchar(max) NULL;
END
GO
