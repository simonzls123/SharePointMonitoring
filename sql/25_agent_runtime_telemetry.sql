-- ============================================================
-- Upgrade 25: Agent runtime resource and log-backlog telemetry.
-- Lets the center distinguish a healthy/caught-up Agent from one that is
-- alive but CPU-throttled, memory-backed-off, spooling, or behind the files.
-- Safe to run repeatedly on SQL Server.
-- ============================================================

IF COL_LENGTH('server_node', 'agent_cpu_percent') IS NULL
    ALTER TABLE [server_node] ADD [agent_cpu_percent] float NULL;
GO
IF COL_LENGTH('server_node', 'agent_private_memory_mb') IS NULL
    ALTER TABLE [server_node] ADD [agent_private_memory_mb] bigint NULL;
GO
IF COL_LENGTH('server_node', 'agent_resource_limited') IS NULL
    ALTER TABLE [server_node] ADD [agent_resource_limited] bit NULL;
GO
IF COL_LENGTH('server_node', 'iis_unread_bytes') IS NULL
    ALTER TABLE [server_node] ADD [iis_unread_bytes] bigint NULL;
GO
IF COL_LENGTH('server_node', 'uls_unread_bytes') IS NULL
    ALTER TABLE [server_node] ADD [uls_unread_bytes] bigint NULL;
GO
IF COL_LENGTH('server_node', 'iis_cursor_lag_seconds') IS NULL
    ALTER TABLE [server_node] ADD [iis_cursor_lag_seconds] int NULL;
GO
IF COL_LENGTH('server_node', 'uls_cursor_lag_seconds') IS NULL
    ALTER TABLE [server_node] ADD [uls_cursor_lag_seconds] int NULL;
GO
IF COL_LENGTH('server_node', 'spool_bytes') IS NULL
    ALTER TABLE [server_node] ADD [spool_bytes] bigint NULL;
GO
IF COL_LENGTH('server_node', 'spool_batch_count') IS NULL
    ALTER TABLE [server_node] ADD [spool_batch_count] int NULL;
GO
IF COL_LENGTH('server_node', 'iis_lines_processed') IS NULL
    ALTER TABLE [server_node] ADD [iis_lines_processed] bigint NULL;
GO
IF COL_LENGTH('server_node', 'iis_bytes_processed') IS NULL
    ALTER TABLE [server_node] ADD [iis_bytes_processed] bigint NULL;
GO
IF COL_LENGTH('server_node', 'uls_lines_processed') IS NULL
    ALTER TABLE [server_node] ADD [uls_lines_processed] bigint NULL;
GO
IF COL_LENGTH('server_node', 'uls_bytes_processed') IS NULL
    ALTER TABLE [server_node] ADD [uls_bytes_processed] bigint NULL;
GO
