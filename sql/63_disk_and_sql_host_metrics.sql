-- 63_disk_and_sql_host_metrics.sql
-- WFE 逐卷空间；SQL 主机 CPU/内存/卷容量。未知值保留 NULL。
SET XACT_ABORT ON;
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

IF COL_LENGTH(N'dbo.server_perf_detail_1min', N'disk_volumes_json') IS NULL
    ALTER TABLE dbo.server_perf_detail_1min ADD disk_volumes_json nvarchar(max) NULL;
IF COL_LENGTH(N'dbo.server_perf_detail_1min', N'top_processes_json') IS NULL
    ALTER TABLE dbo.server_perf_detail_1min ADD top_processes_json nvarchar(max) NULL;
IF COL_LENGTH(N'dbo.process_forensics_snapshot', N'dump_path') IS NULL
    ALTER TABLE dbo.process_forensics_snapshot ADD dump_path nvarchar(2000) NULL;
IF COL_LENGTH(N'dbo.process_forensics_snapshot', N'dump_bytes') IS NULL
    ALTER TABLE dbo.process_forensics_snapshot ADD dump_bytes bigint NULL;
IF COL_LENGTH(N'dbo.process_forensics_snapshot', N'dump_status') IS NULL
    ALTER TABLE dbo.process_forensics_snapshot ADD dump_status nvarchar(100) NULL;
GO

IF COL_LENGTH(N'dbo.sql_perf_1min', N'host_cpu_percent') IS NULL
    ALTER TABLE dbo.sql_perf_1min ADD host_cpu_percent decimal(10,2) NULL;
IF COL_LENGTH(N'dbo.sql_perf_1min', N'physical_memory_mb') IS NULL
    ALTER TABLE dbo.sql_perf_1min ADD physical_memory_mb bigint NULL;
IF COL_LENGTH(N'dbo.sql_perf_1min', N'available_physical_memory_mb') IS NULL
    ALTER TABLE dbo.sql_perf_1min ADD available_physical_memory_mb bigint NULL;
IF COL_LENGTH(N'dbo.sql_perf_1min', N'volume_metrics_json') IS NULL
    ALTER TABLE dbo.sql_perf_1min ADD volume_metrics_json nvarchar(max) NULL;
GO

IF OBJECT_ID(N'dbo.sql_perf_hourly', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.sql_perf_hourly', N'host_cpu_avg') IS NULL
        ALTER TABLE dbo.sql_perf_hourly ADD host_cpu_avg decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.sql_perf_hourly', N'host_cpu_p95') IS NULL
        ALTER TABLE dbo.sql_perf_hourly ADD host_cpu_p95 decimal(10,2) NULL;
    IF COL_LENGTH(N'dbo.sql_perf_hourly', N'physical_memory_mb') IS NULL
        ALTER TABLE dbo.sql_perf_hourly ADD physical_memory_mb bigint NULL;
    IF COL_LENGTH(N'dbo.sql_perf_hourly', N'available_physical_memory_min_mb') IS NULL
        ALTER TABLE dbo.sql_perf_hourly ADD available_physical_memory_min_mb bigint NULL;
    IF COL_LENGTH(N'dbo.sql_perf_hourly', N'available_physical_memory_avg_percent') IS NULL
        ALTER TABLE dbo.sql_perf_hourly ADD available_physical_memory_avg_percent decimal(10,2) NULL;
END
GO

IF OBJECT_ID(N'ingest.usp_ingest_server_perf_advanced_v1', N'P') IS NOT NULL
    DROP PROCEDURE ingest.usp_ingest_server_perf_advanced_v1;
IF TYPE_ID(N'ingest.ServerPerfDetailV1') IS NOT NULL
    DROP TYPE ingest.ServerPerfDetailV1;
IF TYPE_ID(N'ingest.W3wpProcessV1') IS NOT NULL
    DROP TYPE ingest.W3wpProcessV1;
IF TYPE_ID(N'ingest.ProcessForensicsV1') IS NOT NULL
    DROP TYPE ingest.ProcessForensicsV1;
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
    page_faults_per_sec             decimal(10,2) NULL,
    disk_volumes_json               nvarchar(max) NULL,
    top_processes_json              nvarchar(max) NULL
);
GO

CREATE TYPE ingest.ProcessForensicsV1 AS TABLE
(
    collect_time                datetime2 NOT NULL,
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
    @w3wp_process ingest.W3wpProcessV1 READONLY,
    @process_forensics ingest.ProcessForensicsV1 READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @principal_name nvarchar(256)=ORIGINAL_LOGIN();
    DECLARE @bound_agent_id nvarchar(100), @server_id bigint;
    SELECT @bound_agent_id=p.agent_id,@server_id=p.server_node_id
    FROM dbo.agent_sql_principal p
    INNER JOIN dbo.server_node s ON s.id=p.server_node_id
    WHERE p.principal_name=@principal_name AND p.agent_id=@agent_id AND p.enabled=1 AND s.agent_id=p.agent_id;
    IF @server_id IS NULL THROW 51190,N'当前 SQL 登录未绑定到有效 Monitoring Agent/ServerNode',1;
    IF @bound_agent_id<>@agent_id THROW 51191,N'批次 AgentId 与 SQL 登录授权身份不一致',1;
    IF NULLIF(LTRIM(RTRIM(@batch_id)),N'') IS NULL OR LEN(@batch_id)>100 THROW 51192,N'batch_id 为空或超出 100 字符',1;
    IF EXISTS(SELECT 1 FROM @server_perf_detail WHERE collect_time IS NULL) THROW 51193,N'高级性能批次缺少 collect_time',1;
    IF EXISTS(SELECT 1 FROM @w3wp_process WHERE collect_time IS NULL OR process_instance=N'') THROW 51194,N'w3wp 批次包含无效行',1;
    IF EXISTS(SELECT 1 FROM @process_forensics WHERE collect_time IS NULL OR trigger_reason=N'') THROW 51195,N'进程异常快照包含无效行',1;

    BEGIN TRY
        BEGIN TRANSACTION;
        ;WITH detail AS (SELECT TOP (1) * FROM @server_perf_detail ORDER BY collect_time DESC)
        INSERT INTO dbo.server_perf_detail_1min
        (
            collect_time, server_id, disk_read_latency_ms, disk_write_latency_ms,
            disk_read_iops, disk_write_iops, disk_queue_length,
            nic_rx_bytes_per_sec, nic_tx_bytes_per_sec, nic_utilization_percent,
            aspnet_requests_per_sec, aspnet_requests_executing, aspnet_requests_rejected_delta,
            gc_time_percent, pages_per_sec, page_faults_per_sec, disk_volumes_json, top_processes_json
        )
        SELECT d.collect_time,@server_id,d.disk_read_latency_ms,d.disk_write_latency_ms,
            d.disk_read_iops,d.disk_write_iops,d.disk_queue_length,d.nic_rx_bytes_per_sec,
            d.nic_tx_bytes_per_sec,d.nic_utilization_percent,d.aspnet_requests_per_sec,
            d.aspnet_requests_executing,d.aspnet_requests_rejected_delta,d.gc_time_percent,
            d.pages_per_sec,d.page_faults_per_sec,d.disk_volumes_json,d.top_processes_json
        FROM detail d
        WHERE NOT EXISTS
        (
            SELECT 1 FROM dbo.server_perf_detail_1min t WITH (UPDLOCK,HOLDLOCK)
            WHERE t.server_id=@server_id AND t.collect_time=d.collect_time
        );

        ;WITH ranked AS
        (
            SELECT *,ROW_NUMBER() OVER(PARTITION BY collect_time,process_instance ORDER BY process_id DESC) rn
            FROM @w3wp_process
        )
        INSERT INTO dbo.w3wp_process_1min
        (
            collect_time,server_id,app_pool_name,process_id,process_instance,cpu_percent,
            private_bytes,working_set_bytes,thread_count,handle_count,gc_time_percent
        )
        SELECT r.collect_time,@server_id,r.app_pool_name,r.process_id,r.process_instance,
            r.cpu_percent,r.private_bytes,r.working_set_bytes,r.thread_count,r.handle_count,r.gc_time_percent
        FROM ranked r
        WHERE r.rn=1 AND NOT EXISTS
        (
            SELECT 1 FROM dbo.w3wp_process_1min t WITH (UPDLOCK,HOLDLOCK)
            WHERE t.server_id=@server_id AND t.collect_time=r.collect_time
              AND t.process_instance=r.process_instance
        );

        INSERT INTO dbo.process_forensics_snapshot
        (
            collect_time, server_id, host_cpu_percent, trigger_reason, process_count,
            processes_json, primary_process_id, primary_process_name,
            primary_executable_path, primary_command_line, primary_cpu_percent,
            primary_private_bytes, primary_thread_count, primary_start_utc,
            primary_parent_process_id, dump_path, dump_bytes, dump_status
        )
        SELECT f.collect_time, @server_id, f.host_cpu_percent, f.trigger_reason, f.process_count,
            f.processes_json, f.primary_process_id, f.primary_process_name,
            f.primary_executable_path, f.primary_command_line, f.primary_cpu_percent,
            f.primary_private_bytes, f.primary_thread_count, f.primary_start_utc,
            f.primary_parent_process_id, f.dump_path, f.dump_bytes, f.dump_status
        FROM @process_forensics f
        WHERE NOT EXISTS
        (
            SELECT 1 FROM dbo.process_forensics_snapshot t WITH (UPDLOCK,HOLDLOCK)
            WHERE t.server_id=@server_id AND t.collect_time=f.collect_time
        );

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

IF OBJECT_ID(N'ingest.usp_ingest_sql_perf_v1', N'P') IS NOT NULL
    DROP PROCEDURE ingest.usp_ingest_sql_perf_v1;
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
    latch_waits_per_sec         decimal(18,2) NULL,
    host_cpu_percent            decimal(10,2) NULL,
    physical_memory_mb          bigint NULL,
    available_physical_memory_mb bigint NULL,
    volume_metrics_json         nvarchar(max) NULL
);
GO

CREATE PROCEDURE ingest.usp_ingest_sql_perf_v1
    @batch_id nvarchar(100), @collector_id nvarchar(100),
    @sql_perf ingest.SqlPerfV1 READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @principal_name nvarchar(256)=ORIGINAL_LOGIN();
    DECLARE @bound_collector_id nvarchar(100), @server_id bigint;
    SELECT @bound_collector_id=p.collector_id,@server_id=p.server_node_id
    FROM dbo.sql_collector_principal p
    INNER JOIN dbo.server_node s ON s.id=p.server_node_id
    WHERE p.principal_name=@principal_name AND p.enabled=1 AND s.agent_id=p.collector_id;
    IF @server_id IS NULL THROW 51210,N'当前 SQL 登录未绑定到有效 SqlCollector/ServerNode',1;
    IF @bound_collector_id<>@collector_id THROW 51211,N'批次 CollectorId 与 SQL 登录授权身份不一致',1;
    IF NULLIF(LTRIM(RTRIM(@batch_id)),N'') IS NULL OR LEN(@batch_id)>100 THROW 51212,N'batch_id 为空或超出 100 字符',1;
    BEGIN TRY
        BEGIN TRANSACTION;
        INSERT INTO dbo.sql_perf_1min
        (
            collect_time,sql_server_id,cpu_percent,memory_used_mb,batch_requests_per_sec,
            transactions_per_sec,compilations_per_sec,recompilations_per_sec,
            buffer_cache_hit_ratio,page_life_expectancy_sec,user_connections,
            lock_waits_per_sec,latch_waits_per_sec,host_cpu_percent,physical_memory_mb,
            available_physical_memory_mb,volume_metrics_json
        )
        SELECT p.collect_time,@server_id,p.cpu_percent,p.memory_used_mb,p.batch_requests_per_sec,
            p.transactions_per_sec,p.compilations_per_sec,p.recompilations_per_sec,
            p.buffer_cache_hit_ratio,p.page_life_expectancy_sec,p.user_connections,
            p.lock_waits_per_sec,p.latch_waits_per_sec,p.host_cpu_percent,p.physical_memory_mb,
            p.available_physical_memory_mb,p.volume_metrics_json
        FROM @sql_perf p
        WHERE NOT EXISTS
        (
            SELECT 1 FROM dbo.sql_perf_1min t WITH (UPDLOCK,HOLDLOCK)
            WHERE t.sql_server_id=@server_id AND t.collect_time=p.collect_time
        );
        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END
GO

IF DATABASE_PRINCIPAL_ID(N'monitoring_agent_ingest') IS NULL
    CREATE ROLE monitoring_agent_ingest AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'monitoring_sql_collector_ingest') IS NULL
    CREATE ROLE monitoring_sql_collector_ingest AUTHORIZATION dbo;
GRANT EXECUTE ON OBJECT::ingest.usp_ingest_server_perf_advanced_v1 TO monitoring_agent_ingest;
GRANT EXECUTE, REFERENCES ON TYPE::ingest.ServerPerfDetailV1 TO monitoring_agent_ingest;
GRANT EXECUTE, REFERENCES ON TYPE::ingest.W3wpProcessV1 TO monitoring_agent_ingest;
GRANT EXECUTE, REFERENCES ON TYPE::ingest.ProcessForensicsV1 TO monitoring_agent_ingest;
GRANT EXECUTE ON OBJECT::ingest.usp_ingest_sql_perf_v1 TO monitoring_sql_collector_ingest;
GRANT EXECUTE, REFERENCES ON TYPE::ingest.SqlPerfV1 TO monitoring_sql_collector_ingest;
GO

-- Direct grants from sql/54 and sql/55 were attached to the old type/procedure.
-- Recreate the explicit grants for existing monitoring principals so a running
-- collector does not fall back to "permission denied" after this migration.
DECLARE @principal sysname;
DECLARE @sql nvarchar(max);
DECLARE principals CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM sys.database_principals
    WHERE type IN ('S', 'U', 'G')
      AND (name = N'monitoring_agent_ingest'
           OR name = N'monitoring_sql_collector_ingest'
           OR name LIKE N'spm_%'
           OR name IN (N'CONTOSO\svc-monitoring', N'NT AUTHORITY\SYSTEM', N'WIN-0HCOS5TO4J1$')
           OR name LIKE N'%WIN-0HCOS5TO4J1%');
OPEN principals;
FETCH NEXT FROM principals INTO @principal;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'
        GRANT EXECUTE ON OBJECT::ingest.usp_ingest_server_perf_advanced_v1 TO ' + QUOTENAME(@principal) + N';
        GRANT EXECUTE, REFERENCES ON TYPE::ingest.ServerPerfDetailV1 TO ' + QUOTENAME(@principal) + N';
        GRANT EXECUTE, REFERENCES ON TYPE::ingest.W3wpProcessV1 TO ' + QUOTENAME(@principal) + N';
        GRANT EXECUTE, REFERENCES ON TYPE::ingest.ProcessForensicsV1 TO ' + QUOTENAME(@principal) + N';
        GRANT EXECUTE ON OBJECT::ingest.usp_ingest_sql_perf_v1 TO ' + QUOTENAME(@principal) + N';
        GRANT EXECUTE, REFERENCES ON TYPE::ingest.SqlPerfV1 TO ' + QUOTENAME(@principal) + N';';
    EXEC sys.sp_executesql @sql;
    FETCH NEXT FROM principals INTO @principal;
END
CLOSE principals;
DEALLOCATE principals;
GO

IF OBJECT_ID(N'dbo.alert_rule', N'U') IS NOT NULL
    UPDATE dbo.alert_rule
    SET scope_type = N'SQL'
    WHERE rule_code = N'SQL_CPU_HIGH'
      AND scope_type <> N'SQL';
GO
