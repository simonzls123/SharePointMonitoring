-- Run only against an isolated disposable database after 01 + 26.
-- Verifies TVP compilation, principal binding, batch idempotency, raw de-dup and summary accumulation.
SET NOCOUNT ON;
SET XACT_ABORT ON;

INSERT INTO [dbo].[environment]([name],[code],[description],[is_active])
VALUES (N'Test',N'TEST',N'Direct ingest smoke test',1);
DECLARE @environment_id bigint = SCOPE_IDENTITY();

INSERT INTO [dbo].[server_node]
    ([environment_id],[server_name],[server_role],[agent_id],[status])
VALUES (@environment_id,N'WFE01',N'WFE',N'WFE01',N'Healthy');
DECLARE @server_id bigint = SCOPE_IDENTITY();

INSERT INTO [dbo].[agent_sql_principal]
    ([principal_name],[agent_id],[server_node_id],[enabled])
VALUES (ORIGINAL_LOGIN(),N'WFE01',@server_id,1);

DECLARE @iis [ingest].[IisRequestRawV1];
DECLARE @summary [ingest].[Request5minSummaryV1];
DECLARE @users [ingest].[IisUserActivityV1];
DECLARE @uls [ingest].[UlsLogRawV1];
DECLARE @events [ingest].[EventLogRawV1];
DECLARE @perf [ingest].[ServerPerfV1];
DECLARE @pools [ingest].[AppPoolStatusV1];
DECLARE @services [ingest].[ServiceStatusV1];

INSERT INTO @iis VALUES
('2026-08-06T10:01:00',N'sp.local',N'GET',N'/docs/a.docx',NULL,N'domain\alice',N'192.0.2.20',
 N'Microsoft-WebDAV-MiniRedir',NULL,N'Download',200,0,0,10000,100,250,N'Document',NULL,N'iis-line-1');

INSERT INTO @summary VALUES
('2026-08-06T10:00:00',NULL,NULL,N'Document',20,2,1,1,123.45,300,500,900,10000,7,N'Exact');

INSERT INTO @users VALUES
(REPLICATE(N'a',64),'2026-08-06T10:00:00',NULL,NULL,N'domain\alice',N'192.0.2.20',N'WindowsWebDAV',N'High',N'Read',
 1,0,20,17,3,2,1,20,0,9,10000,100,'2026-08-06T10:00:01','2026-08-06T10:04:59',N'/docs/a.docx',N'Microsoft-WebDAV-MiniRedir');

INSERT INTO @uls VALUES
('2026-08-06T10:01:00',N'w3wp',N'SharePoint Foundation',N'Runtime',N'Unexpected',N'abc',N'demo',N'WFE01',3,N'uls-line-1');

INSERT INTO @perf VALUES
('2026-08-06T10:01:00',35.00,1.00,8192,50.00,40.00,120,0,0);

EXEC [ingest].[usp_ingest_monitoring_batch_v1]
    @batch_id=N'smoke-batch-1',@agent_id=N'WFE01',@iis_raw=@iis,@request_summary=@summary,
    @user_activity=@users,@uls_raw=@uls,@event_raw=@events,@server_perf=@perf,@app_pool=@pools,@service_status=@services;

-- Lost acknowledgement retry: must be a no-op.
EXEC [ingest].[usp_ingest_monitoring_batch_v1]
    @batch_id=N'smoke-batch-1',@agent_id=N'WFE01',@iis_raw=@iis,@request_summary=@summary,
    @user_activity=@users,@uls_raw=@uls,@event_raw=@events,@server_perf=@perf,@app_pool=@pools,@service_status=@services;

IF (SELECT COUNT(*) FROM [dbo].[ingest_batch]) <> 1 THROW 51101, N'batch idempotency failed', 1;
IF (SELECT COUNT(*) FROM [dbo].[iis_request_raw]) <> 1 THROW 51102, N'IIS first insert failed', 1;
IF (SELECT [request_count] FROM [dbo].[request_5min_summary]) <> 20 THROW 51103, N'summary duplicated on retry', 1;
IF (SELECT [request_count] FROM [dbo].[iis_user_activity_5min]) <> 20 THROW 51104, N'user activity duplicated on retry', 1;
IF (SELECT COUNT(*) FROM [dbo].[server_perf_1min]) <> 1 THROW 51105, N'perf duplicated on retry', 1;

-- New byte-range batch: summaries accumulate; identical raw line keys remain one row.
EXEC [ingest].[usp_ingest_monitoring_batch_v1]
    @batch_id=N'smoke-batch-2',@agent_id=N'WFE01',@iis_raw=@iis,@request_summary=@summary,
    @user_activity=@users,@uls_raw=@uls,@event_raw=@events,@server_perf=@perf,@app_pool=@pools,@service_status=@services;

IF (SELECT COUNT(*) FROM [dbo].[ingest_batch]) <> 2 THROW 51106, N'second batch not committed', 1;
IF (SELECT COUNT(*) FROM [dbo].[iis_request_raw]) <> 1 THROW 51107, N'IIS line-key de-dup failed', 1;
IF (SELECT COUNT(*) FROM [dbo].[uls_log_raw]) <> 1 THROW 51108, N'ULS line-key de-dup failed', 1;
IF (SELECT [request_count] FROM [dbo].[request_5min_summary]) <> 40 THROW 51109, N'summary accumulation failed', 1;
IF (SELECT [request_count] FROM [dbo].[iis_user_activity_5min]) <> 40 THROW 51110, N'user activity accumulation failed', 1;
IF EXISTS (SELECT 1 FROM [dbo].[iis_request_raw] WHERE [server_id] <> @server_id) THROW 51111, N'server identity binding failed', 1;

SELECT N'PASS' AS [result], @server_id AS [server_id],
       (SELECT [request_count] FROM [dbo].[request_5min_summary]) AS [request_count],
       (SELECT [request_count] FROM [dbo].[iis_user_activity_5min]) AS [user_request_count];
