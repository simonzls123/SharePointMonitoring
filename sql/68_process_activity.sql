-- Bounded process observations and short ETW evidence. No dump/ETL storage.
SET XACT_ABORT ON;
GO
IF OBJECT_ID(N'dbo.process_activity_latest', N'U') IS NULL
CREATE TABLE dbo.process_activity_latest (
    server_id bigint NOT NULL PRIMARY KEY REFERENCES dbo.server_node(id),
    observed_utc datetime2 NOT NULL, received_utc datetime2 NOT NULL,
    instance_id nvarchar(32) NOT NULL, sequence bigint NOT NULL, payload nvarchar(max) NOT NULL
);
IF OBJECT_ID(N'dbo.process_activity_history', N'U') IS NULL
CREATE TABLE dbo.process_activity_history (
    server_id bigint NOT NULL REFERENCES dbo.server_node(id), bucket_utc datetime2 NOT NULL,
    observed_utc datetime2 NOT NULL, payload nvarchar(max) NOT NULL,
    CONSTRAINT PK_process_activity_history PRIMARY KEY(server_id, bucket_utc)
);
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.process_activity_history') AND name=N'IX_process_activity_history_retention')
CREATE INDEX IX_process_activity_history_retention ON dbo.process_activity_history(bucket_utc);
IF OBJECT_ID(N'dbo.process_activity_request', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.process_activity_request (
        id uniqueidentifier NOT NULL PRIMARY KEY, server_id bigint NOT NULL REFERENCES dbo.server_node(id),
        process_id int NOT NULL, start_utc_ticks bigint NOT NULL, mode nvarchar(10) NOT NULL,
        status nvarchar(20) NOT NULL, created_utc datetime2 NOT NULL, expires_utc datetime2 NOT NULL,
        requested_by nvarchar(256) NOT NULL, lease_id uniqueidentifier NULL,
        claimed_utc datetime2 NULL, completed_utc datetime2 NULL, session_id uniqueidentifier NULL
    );
    CREATE INDEX IX_process_activity_request_queue ON dbo.process_activity_request(server_id,status,created_utc);
    CREATE INDEX IX_process_activity_request_retention ON dbo.process_activity_request(created_utc);
END;
IF OBJECT_ID(N'dbo.process_activity_result', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.process_activity_result (
        session_id uniqueidentifier NOT NULL PRIMARY KEY, server_id bigint NOT NULL REFERENCES dbo.server_node(id),
        process_id int NOT NULL, start_utc_ticks bigint NOT NULL, mode nvarchar(10) NOT NULL,
        started_utc datetime2 NOT NULL, completed_utc datetime2 NOT NULL,
        received_utc datetime2 NOT NULL, request_id uniqueidentifier NULL,
        status nvarchar(80) NOT NULL, payload nvarchar(max) NOT NULL
    );
    CREATE INDEX IX_process_activity_result_server_time ON dbo.process_activity_result(server_id,started_utc DESC);
    CREATE INDEX IX_process_activity_result_retention ON dbo.process_activity_result(received_utc);
END;
GO
CREATE OR ALTER PROCEDURE ingest.usp_process_activity_v1
    @agent_id nvarchar(100), @operation nvarchar(20), @payload nvarchar(max) = NULL,
    @session_id uniqueidentifier = NULL, @request_id uniqueidentifier = NULL, @lease_id uniqueidentifier = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
    SET LOCK_TIMEOUT 3000;
    DECLARE @bound_agent nvarchar(100), @server bigint, @now datetime2 = SYSUTCDATETIME();
    SELECT @bound_agent=p.agent_id,@server=p.server_node_id
    FROM dbo.agent_sql_principal p JOIN dbo.server_node s ON s.id=p.server_node_id
    WHERE p.principal_name=ORIGINAL_LOGIN() AND p.agent_id=@agent_id
      AND p.enabled=1 AND s.agent_id=p.agent_id;
    IF @server IS NULL THROW 51190,N'SQL login is not bound to an enabled agent',1;
    IF @agent_id IS NULL OR @agent_id<>@bound_agent THROW 51191,N'Agent identity mismatch',1;

    IF @operation=N'Claim'
    BEGIN
        BEGIN TRANSACTION;
        UPDATE dbo.process_activity_request SET status=N'Expired',completed_utc=@now
        WHERE server_id=@server AND ((status=N'Queued' AND expires_utc<=@now)
            OR (status=N'Running' AND claimed_utc<DATEADD(second,-90,@now)));
        ;WITH next_request AS (
            SELECT TOP(1) * FROM dbo.process_activity_request WITH(UPDLOCK,READPAST,READCOMMITTEDLOCK)
            WHERE server_id=@server AND status=N'Queued' AND expires_utc>@now ORDER BY created_utc
        )
        UPDATE next_request SET status=N'Running',lease_id=NEWID(),claimed_utc=@now
        OUTPUT inserted.id,inserted.process_id,inserted.start_utc_ticks,inserted.mode,inserted.lease_id;
        COMMIT;
        RETURN;
    END;
    IF @operation NOT IN (N'Latest',N'Result') OR @operation IS NULL
        THROW 51201,N'Unknown process activity operation',1;
    IF @payload IS NULL OR ISJSON(@payload)<>1 OR DATALENGTH(@payload)>2252800
        THROW 51202,N'Invalid or oversized process activity payload',1;

    IF @operation=N'Latest'
    BEGIN
        DECLARE @observed datetime2=TRY_CONVERT(datetime2,JSON_VALUE(@payload,'$.observedUtc')),
            @instance nvarchar(32)=JSON_VALUE(@payload,'$.instanceId'),
            @sequence bigint=TRY_CONVERT(bigint,JSON_VALUE(@payload,'$.sequence'));
        IF @observed IS NULL OR @observed>DATEADD(minute,1,@now) OR @observed<DATEADD(minute,-10,@now)
            OR NULLIF(@instance,N'') IS NULL OR @sequence IS NULL OR @sequence<=0
            OR DATALENGTH(@payload)>262144 OR JSON_QUERY(@payload,'$.items') IS NULL
            OR (SELECT COUNT(*) FROM OPENJSON(@payload,'$.items'))>128
            THROW 51203,N'Invalid, stale or oversized process observation',1;
        BEGIN TRANSACTION;
        IF NOT EXISTS(SELECT 1 FROM dbo.process_activity_latest WITH(UPDLOCK,HOLDLOCK) WHERE server_id=@server)
            INSERT dbo.process_activity_latest VALUES(@server,@observed,@now,@instance,@sequence,@payload);
        ELSE
            UPDATE dbo.process_activity_latest SET observed_utc=@observed,received_utc=@now,
                instance_id=@instance,sequence=@sequence,payload=@payload
            WHERE server_id=@server AND observed_utc<=@observed
                AND (instance_id<>@instance OR sequence<@sequence);
        DECLARE @bucket datetime2=DATEADD(minute,DATEDIFF(minute,CONVERT(datetime2,'20000101'),@observed),CONVERT(datetime2,'20000101'));
        IF NOT EXISTS(SELECT 1 FROM dbo.process_activity_history WITH(UPDLOCK,HOLDLOCK) WHERE server_id=@server AND bucket_utc=@bucket)
            INSERT dbo.process_activity_history VALUES(@server,@bucket,@observed,@payload);
        COMMIT;
        RETURN;
    END;

    DECLARE @pid int=TRY_CONVERT(int,JSON_VALUE(@payload,'$.processId')),
        @ticks bigint=TRY_CONVERT(bigint,JSON_VALUE(@payload,'$.startUtcTicks')),
        @mode nvarchar(10)=JSON_VALUE(@payload,'$.mode'),
        @started datetime2=TRY_CONVERT(datetime2,JSON_VALUE(@payload,'$.startedUtc')),
        @completed datetime2=TRY_CONVERT(datetime2,JSON_VALUE(@payload,'$.completedUtc')),
        @status nvarchar(80)=JSON_VALUE(@payload,'$.result.status'),
        @jsonSession uniqueidentifier=TRY_CONVERT(uniqueidentifier,JSON_VALUE(@payload,'$.sessionId')),
        @jsonRequest uniqueidentifier=TRY_CONVERT(uniqueidentifier,JSON_VALUE(@payload,'$.requestId')),
        @jsonLease uniqueidentifier=TRY_CONVERT(uniqueidentifier,JSON_VALUE(@payload,'$.leaseId'));
    IF @session_id IS NULL OR @jsonSession IS NULL OR @session_id<>@jsonSession OR @pid IS NULL OR @pid<=4
        OR @ticks IS NULL OR @ticks<=0 OR @mode IS NULL OR @mode NOT IN(N'Cpu',N'Memory',N'Auto')
        OR @started IS NULL OR @completed IS NULL OR @completed<@started OR @completed>DATEADD(minute,1,@now)
        OR NULLIF(@status,N'') IS NULL
        OR (@request_id IS NULL AND @jsonRequest IS NOT NULL) OR (@request_id IS NOT NULL AND (@jsonRequest IS NULL OR @request_id<>@jsonRequest))
        OR (@lease_id IS NULL AND @jsonLease IS NOT NULL) OR (@lease_id IS NOT NULL AND (@jsonLease IS NULL OR @lease_id<>@jsonLease))
        THROW 51204,N'Invalid process diagnostic result identity',1;
    BEGIN TRANSACTION;
    IF @request_id IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.process_activity_request WITH(UPDLOCK,HOLDLOCK)
        WHERE id=@request_id AND server_id=@server AND lease_id=@lease_id AND process_id=@pid AND start_utc_ticks=@ticks AND mode=@mode)
        THROW 51205,N'Diagnostic request lease mismatch',1;
    IF EXISTS(SELECT 1 FROM dbo.process_activity_result WITH(UPDLOCK,HOLDLOCK) WHERE session_id=@session_id AND server_id<>@server)
        THROW 51206,N'Diagnostic session identity mismatch',1;
    IF NOT EXISTS(SELECT 1 FROM dbo.process_activity_result WITH(UPDLOCK,HOLDLOCK) WHERE session_id=@session_id)
        INSERT dbo.process_activity_result VALUES(@session_id,@server,@pid,@ticks,@mode,@started,@completed,@now,@request_id,@status,@payload);
    IF @request_id IS NOT NULL
        UPDATE dbo.process_activity_request SET status=N'Completed',completed_utc=@now,session_id=@session_id
        WHERE id=@request_id AND server_id=@server AND lease_id=@lease_id;
    COMMIT;
END;
GO
GRANT EXECUTE ON OBJECT::ingest.usp_process_activity_v1 TO monitoring_agent_ingest;
GO
-- Older provisioning granted procedures directly instead of using the ingest role.
-- Extend only enabled, identity-bound users already granted the original ingest
-- procedure. Preserve explicit denial of the new diagnostic procedure.
DECLARE @legacyGrants nvarchar(max)=N'';
SELECT @legacyGrants=@legacyGrants+N'GRANT EXECUTE ON OBJECT::ingest.usp_process_activity_v1 TO '+QUOTENAME(u.name)+N';'
FROM dbo.agent_sql_principal p
JOIN sys.server_principals l ON l.name=p.principal_name
JOIN sys.database_principals u ON u.sid=l.sid
WHERE p.enabled=1 AND EXISTS(SELECT 1 FROM sys.database_permissions g
    WHERE g.grantee_principal_id=u.principal_id AND g.class=1
      AND g.major_id=OBJECT_ID(N'ingest.usp_ingest_monitoring_batch_v1')
      AND g.permission_name=N'EXECUTE' AND g.state IN(N'G',N'W'))
AND NOT EXISTS(SELECT 1 FROM sys.database_permissions d
    WHERE d.grantee_principal_id=u.principal_id AND d.class=1
      AND d.major_id=OBJECT_ID(N'ingest.usp_process_activity_v1')
      AND d.permission_name=N'EXECUTE' AND d.state=N'D');
IF LEN(@legacyGrants)>0 EXEC sys.sp_executesql @legacyGrants;
GO
IF OBJECT_ID(N'dbo.schema_migration_history',N'U') IS NOT NULL
EXEC(N'IF NOT EXISTS(SELECT 1 FROM dbo.schema_migration_history WHERE script_name=N''68_process_activity.sql'')
INSERT dbo.schema_migration_history(script_name,applied_at,baselined) VALUES(N''68_process_activity.sql'',SYSUTCDATETIME(),0);');
GO
