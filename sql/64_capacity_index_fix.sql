-- 64_capacity_index_fix.sql
-- Avoid SQL Server 1700-byte key-limit warning on long client URLs.
SET XACT_ABORT ON;
GO

IF EXISTS (SELECT 1 FROM sys.indexes
           WHERE name = N'ix_client_latency_observation_url_time'
             AND object_id = OBJECT_ID(N'dbo.client_latency_observation'))
    DROP INDEX ix_client_latency_observation_url_time ON dbo.client_latency_observation;
GO

IF OBJECT_ID(N'dbo.client_latency_observation', N'U') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes
                   WHERE name = N'ix_client_latency_observation_url_time'
                     AND object_id = OBJECT_ID(N'dbo.client_latency_observation'))
    CREATE INDEX ix_client_latency_observation_url_time
        ON dbo.client_latency_observation(recorded_at_utc DESC);
GO
