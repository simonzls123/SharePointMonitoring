-- 61_worker_heartbeat.sql
-- Worker 自身心跳，供容量数据健康判断 Worker 是否停摆。
SET XACT_ABORT ON;
GO

IF OBJECT_ID(N'dbo.worker_heartbeat', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.worker_heartbeat
    (
        id              bigint NOT NULL
            CONSTRAINT pk_worker_heartbeat PRIMARY KEY,
        started_utc     datetime2 NOT NULL,
        last_seen_utc   datetime2 NOT NULL,
        status          nvarchar(30) NOT NULL,
        version         nvarchar(50) NULL
    );
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='ix_worker_heartbeat_last_seen'
               AND object_id=OBJECT_ID(N'dbo.worker_heartbeat'))
    CREATE INDEX ix_worker_heartbeat_last_seen
        ON dbo.worker_heartbeat(last_seen_utc DESC);
GO
