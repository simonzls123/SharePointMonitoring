-- 65_process_forensics_columns.sql
-- Repair path for environments where an earlier 63 build did not add the
-- process evidence column; safe to run repeatedly.
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.server_perf_detail_1min', N'U') IS NOT NULL
   AND COL_LENGTH(N'dbo.server_perf_detail_1min', N'top_processes_json') IS NULL
    ALTER TABLE dbo.server_perf_detail_1min ADD top_processes_json nvarchar(max) NULL;
GO

IF OBJECT_ID(N'dbo.process_forensics_snapshot', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.process_forensics_snapshot', N'dump_path') IS NULL
        ALTER TABLE dbo.process_forensics_snapshot ADD dump_path nvarchar(2000) NULL;
    IF COL_LENGTH(N'dbo.process_forensics_snapshot', N'dump_bytes') IS NULL
        ALTER TABLE dbo.process_forensics_snapshot ADD dump_bytes bigint NULL;
    IF COL_LENGTH(N'dbo.process_forensics_snapshot', N'dump_status') IS NULL
        ALTER TABLE dbo.process_forensics_snapshot ADD dump_status nvarchar(100) NULL;
END
GO
