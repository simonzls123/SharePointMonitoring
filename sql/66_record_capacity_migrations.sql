-- 66_record_capacity_migrations.sql
-- The capacity/probe/process migrations may be applied manually in the field.
-- Record their successful application so /api/health/full reports the real schema.
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.schema_migration_history', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM dbo.schema_migration_history WHERE script_name = N'62_capacity_operations.sql')
        INSERT INTO dbo.schema_migration_history(script_name, applied_at, baselined)
        VALUES (N'62_capacity_operations.sql', SYSUTCDATETIME(), 0);
    IF NOT EXISTS (SELECT 1 FROM dbo.schema_migration_history WHERE script_name = N'63_disk_and_sql_host_metrics.sql')
        INSERT INTO dbo.schema_migration_history(script_name, applied_at, baselined)
        VALUES (N'63_disk_and_sql_host_metrics.sql', SYSUTCDATETIME(), 0);
    IF NOT EXISTS (SELECT 1 FROM dbo.schema_migration_history WHERE script_name = N'64_capacity_index_fix.sql')
        INSERT INTO dbo.schema_migration_history(script_name, applied_at, baselined)
        VALUES (N'64_capacity_index_fix.sql', SYSUTCDATETIME(), 0);
    IF NOT EXISTS (SELECT 1 FROM dbo.schema_migration_history WHERE script_name = N'65_process_forensics_columns.sql')
        INSERT INTO dbo.schema_migration_history(script_name, applied_at, baselined)
        VALUES (N'65_process_forensics_columns.sql', SYSUTCDATETIME(), 0);
END
GO
