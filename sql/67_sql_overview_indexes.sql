-- 67_sql_overview_indexes.sql
-- /api/sql/overview resolves the latest complete batch per SQL target.
-- Existing indexes start with collect_time, which forces large scans when the
-- API groups by sql_server_id. Add server-first covering indexes so both the
-- bounded latest-batch lookup and the returned columns stay in the index.
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.sql_connection_1min', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'ix_sql_connection_1min_server_time'
                     AND object_id = OBJECT_ID(N'dbo.sql_connection_1min'))
    CREATE INDEX ix_sql_connection_1min_server_time
        ON dbo.sql_connection_1min(sql_server_id, collect_time DESC)
        INCLUDE (database_name, connection_count);
GO

IF OBJECT_ID(N'dbo.sql_request_1min', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'ix_sql_request_1min_server_time'
                     AND object_id = OBJECT_ID(N'dbo.sql_request_1min'))
    CREATE INDEX ix_sql_request_1min_server_time
        ON dbo.sql_request_1min(sql_server_id, collect_time DESC)
        INCLUDE (database_name, active_requests, blocked_sessions, max_blocking_seconds);
GO

IF OBJECT_ID(N'dbo.sql_wait_delta_5min', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'ix_sql_wait_delta_5min_server_time'
                     AND object_id = OBJECT_ID(N'dbo.sql_wait_delta_5min'))
    CREATE INDEX ix_sql_wait_delta_5min_server_time
        ON dbo.sql_wait_delta_5min(sql_server_id, bucket_start DESC)
        INCLUDE (wait_type, waiting_tasks_delta, wait_time_ms_delta, signal_wait_time_ms_delta);
GO

IF OBJECT_ID(N'dbo.sql_file_io_1min', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'ix_sql_file_io_1min_server_time'
                     AND object_id = OBJECT_ID(N'dbo.sql_file_io_1min'))
    CREATE INDEX ix_sql_file_io_1min_server_time
        ON dbo.sql_file_io_1min(sql_server_id, collect_time DESC)
        INCLUDE (database_name, file_type, read_latency_ms, write_latency_ms);
GO

IF OBJECT_ID(N'dbo.schema_migration_history', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.schema_migration_history
                   WHERE script_name = N'67_sql_overview_indexes.sql')
    INSERT INTO dbo.schema_migration_history(script_name, applied_at, baselined)
    VALUES (N'67_sql_overview_indexes.sql', SYSUTCDATETIME(), 0);
GO
