-- 52_capacity_hourly_webdav_column.sql
-- The field stores WebDAV operations, not HTTP request count.
SET XACT_ABORT ON;
GO

IF COL_LENGTH('dbo.capacity_hourly','webdav_request_count') IS NOT NULL
   AND COL_LENGTH('dbo.capacity_hourly','webdav_operation_count') IS NULL
BEGIN
    EXEC sp_rename 'dbo.capacity_hourly.webdav_request_count', 'webdav_operation_count', 'COLUMN';
END
GO
