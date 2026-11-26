-- 51_capacity_hourly_column_alignment.sql
-- Align the capacity column with EFCore.NamingConventions' digit-boundary behavior.
SET XACT_ABORT ON;
GO

IF COL_LENGTH('dbo.capacity_hourly','status503_count') IS NOT NULL
   AND COL_LENGTH('dbo.capacity_hourly','status503count') IS NULL
BEGIN
    EXEC sp_rename 'dbo.capacity_hourly.status503_count', 'status503count', 'COLUMN';
END
GO
