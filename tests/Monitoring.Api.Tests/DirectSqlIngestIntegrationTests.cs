using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Monitoring.Agent.Upload;
using Monitoring.SqlCollector.Sql;

namespace Monitoring.Api.Tests;

public sealed class DirectSqlIngestIntegrationTests
{
    [Fact]
    [Trait("Category", "LocalDbIntegration")]
    public async Task SqlStoredProcedureClient_SendsOneTypedBatchAndRetryIsIdempotent()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_LOCALDB_INTEGRATION"), "1", StringComparison.Ordinal))
            return;

        var database = "Codex_SPM_DirectClient_" + Guid.NewGuid().ToString("N");
        Assert.Matches("^Codex_SPM_DirectClient_[0-9a-f]{32}$", database);
        var master = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=True;Encrypt=False;TrustServerCertificate=True";
        var connectionString = $"Server=(localdb)\\MSSQLLocalDB;Database={database};Integrated Security=True;Encrypt=False;TrustServerCertificate=True";

        await ExecuteAsync(master, $"CREATE DATABASE [{database}]");
        try
        {
            var root = FindWorkspaceRoot();
            await ExecuteScriptAsync(connectionString, await File.ReadAllTextAsync(Path.Combine(root, "sql", "01_init_schema_sqlserver.sql")));
            await ExecuteScriptAsync(connectionString, await File.ReadAllTextAsync(Path.Combine(root, "sql", "26_agent_direct_sql_ingest.sql")));
            await ExecuteAsync(connectionString, """
                INSERT INTO environment(name,code,description,is_active) VALUES(N'Test',N'TEST',N'client test',1);
                DECLARE @environment_id bigint=SCOPE_IDENTITY();
                INSERT INTO server_node(environment_id,server_name,server_role,agent_id,status)
                VALUES(@environment_id,N'WFE01',N'WFE',N'WFE01',N'Healthy');
                DECLARE @server_id bigint=SCOPE_IDENTITY();
                INSERT INTO agent_sql_principal(principal_name,agent_id,server_node_id,enabled)
                VALUES(ORIGINAL_LOGIN(),N'WFE01',@server_id,1);
                """);

            const string json = """
                {
                  "batchId":"client-batch-1",
                  "agentId":"WFE01",
                  "items":[
                    {"type":"iis_request","payload":{"serverId":999,"requestTime":"2026-08-06T10:00:01Z","csHost":"sp.local","csMethod":"GET","uriStem":"/docs/a.docx","uriQuery":null,"username":"domain\\alice","clientIp":"192.0.2.20","userAgent":"Microsoft-WebDAV-MiniRedir","referer":null,"action":"Download","statusCode":200,"subStatus":0,"win32Status":0,"bytesSent":10000,"bytesReceived":100,"timeTakenMs":250,"requestType":"Document","siteCollectionId":null,"lineKey":"client-iis-key"}},
                    {"type":"request_5min","payload":{"serverId":999,"bucketStart":"2026-08-06T10:00:00Z","webApplicationId":null,"siteCollectionId":null,"requestType":"Document","requestCount":20,"error4xxCount":2,"error5xxCount":1,"status503Count":1,"avgMs":123.45,"p95Ms":300,"p99Ms":500,"maxMs":900,"bytesSent":10000,"uniqueUserCount":7,"percentileQuality":"Exact"}},
                    {"type":"iis_user_5min","payload":{"serverId":999,"bucketStart":"2026-08-06T10:00:00Z","webApplicationId":null,"siteCollectionId":null,"username":"domain\\alice","clientIp":"192.0.2.20","clientFamily":"WindowsWebDAV","clientConfidence":"High","actionGroup":"Read","isWebDav":true,"isAutomation":false,"requestCount":20,"successCount":17,"failureCount":3,"error4xxCount":2,"error5xxCount":1,"webDavOperationCount":20,"writeOperationCount":0,"distinctUriCount":9,"bytesSent":10000,"bytesReceived":100,"firstSeenUtc":"2026-08-06T10:00:01Z","lastSeenUtc":"2026-08-06T10:04:59Z","sampleUri":"/docs/a.docx","sampleUserAgent":"Microsoft-WebDAV-MiniRedir"}},
                    {"type":"uls_log","payload":{"serverId":999,"timestamp":"2026-08-06T10:01:00Z","process":"w3wp","product":"SharePoint Foundation","category":"Runtime","level":"Unexpected","correlationId":"abc","message":"demo","serverName":"WFE01","occurrenceCount":3,"lineKey":"client-uls-key"}},
                    {"type":"event_log","payload":{"serverId":999,"timeCreated":"2026-08-06T10:01:30Z","logName":"Application","eventId":1001,"provider":"DemoProvider","level":2,"machineName":"WFE01","message":"demo event","correlationActivityId":null,"lineKey":"client-event-key"}},
                    {"type":"server_perf","payload":{"serverId":999,"collectTime":"2026-08-06T10:02:00Z","cpuPercent":35.0,"processorQueueLength":1.0,"memoryAvailableMb":8192,"memoryAvailablePercent":50.0,"diskFreePercentMin":40.0,"iisCurrentConnections":120,"aspnetRequestsQueued":0,"aspnetRequestWaitTimeMs":0}},
                    {"type":"app_pool","payload":{"serverId":999,"collectTime":"2026-08-06T10:02:00Z","name":"SharePoint - 80","state":"Started","processId":4321,"lastRecycleUtc":null,"unplannedRecycleCount24h":0}},
                    {"type":"service_status","payload":{"serverId":999,"collectTime":"2026-08-06T10:02:00Z","serviceName":"W3SVC","displayName":"World Wide Web Publishing Service","status":"Running"}}
                  ]
                }
                """;
            var client = new SqlStoredProcedureUploadClient(
                connectionString, "WFE01", requireSecureTransport: false, requireIntegratedSecurity: true);

            Assert.True((await client.SendAsync(json)).Delivered);
            Assert.True((await client.SendAsync(json)).Delivered);

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT
                  (SELECT COUNT(*) FROM ingest_batch),
                  (SELECT COUNT(*) FROM iis_request_raw),
                  (SELECT COUNT(*) FROM uls_log_raw),
                  (SELECT COUNT(*) FROM event_log_raw),
                  (SELECT COUNT(*) FROM server_perf_1min),
                  (SELECT COUNT(*) FROM app_pool_status),
                  (SELECT COUNT(*) FROM windows_service_status),
                  (SELECT request_count FROM request_5min_summary),
                  (SELECT request_count FROM iis_user_activity_5min),
                  (SELECT MIN(server_id) FROM request_5min_summary),
                  (SELECT MIN(server_id) FROM iis_request_raw)
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt32(2));
            Assert.Equal(1, reader.GetInt32(3));
            Assert.Equal(1, reader.GetInt32(4));
            Assert.Equal(1, reader.GetInt32(5));
            Assert.Equal(1, reader.GetInt32(6));
            Assert.Equal(20, reader.GetInt64(7));
            Assert.Equal(20, reader.GetInt64(8));
            Assert.Equal(1, reader.GetInt64(9)); // payload 的伪造 serverId=999 被 SQL 登录映射覆盖
            Assert.Equal(1, reader.GetInt64(10));
        }
        finally
        {
            await ExecuteAsync(master,
                $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END");
        }
    }

    [Fact]
    [Trait("Category", "LocalDbIntegration")]
    public async Task SqlCollectorWriter_SendsTypedBatchDirectlyAndBoundServerIdWins()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("RUN_LOCALDB_INTEGRATION"), "1", StringComparison.Ordinal))
            return;

        var database = "Codex_SPM_SqlCollector_" + Guid.NewGuid().ToString("N");
        Assert.Matches("^Codex_SPM_SqlCollector_[0-9a-f]{32}$", database);
        var master = "Server=(localdb)\\MSSQLLocalDB;Database=master;Integrated Security=True;Encrypt=False;TrustServerCertificate=True";
        var connectionString = $"Server=(localdb)\\MSSQLLocalDB;Database={database};Integrated Security=True;Encrypt=False;TrustServerCertificate=True";

        await ExecuteAsync(master, $"CREATE DATABASE [{database}]");
        try
        {
            var root = FindWorkspaceRoot();
            await ExecuteScriptAsync(connectionString, await File.ReadAllTextAsync(Path.Combine(root, "sql", "01_init_schema_sqlserver.sql")));
            await ExecuteScriptAsync(connectionString, await File.ReadAllTextAsync(Path.Combine(root, "sql", "27_sqlcollector_direct_sql_ingest.sql")));
            await ExecuteAsync(connectionString, """
                INSERT INTO environment(name,code,description,is_active) VALUES(N'Test',N'TEST',N'collector test',1);
                DECLARE @environment_id bigint=SCOPE_IDENTITY();
                INSERT INTO server_node(environment_id,server_name,server_role,agent_id,status)
                VALUES(@environment_id,N'SQL01',N'SQL',NULL,N'Healthy');
                DECLARE @server_id bigint=SCOPE_IDENTITY();
                INSERT INTO sql_collector_principal(principal_name,collector_id,server_node_id,enabled)
                VALUES(ORIGINAL_LOGIN(),N'SQLCOLLECTOR-4',@server_id,1);
                """);

            const string json = """
                {
                  "batchId":"sqlcollector-batch-1",
                  "collectorId":"SQLCOLLECTOR-4",
                  "items":[
                    {"type":"sql_connection","payload":{"collectTime":"2026-08-06T10:00:00Z","sqlServerId":999,"databaseName":"DB1","hostName":"APP1","loginName":"domain\\user","programName":"App","status":"sleeping","connectionCount":2}},
                    {"type":"sql_tempdb","payload":{"collectTime":"2026-08-06T10:00:00Z","sqlServerId":999,"totalSizeBytes":1000,"usedBytes":400,"versionStoreBytes":100,"userObjectsBytes":200,"internalObjectsBytes":100,"usedPercent":40.0}},
                    {"type":"sql_top_query","payload":{"collectTime":"2026-08-06T10:00:00Z","sqlServerId":999,"queryHash":"0x01","databaseName":"DB1","executionCount":3,"totalWorkerTimeMs":4,"totalElapsedTimeMs":5,"totalLogicalReads":6,"totalLogicalWrites":7,"avgWorkerTimeMs":1,"avgElapsedTimeMs":2,"sqlText":"SELECT 1","queryPlanXml":"<plan/>"}}
                  ]
                }
                """;
            var writer = new SqlCollectorStoredProcedureWriter(
                connectionString, "SQLCOLLECTOR-4", requireSecureTransport: false, requireIntegratedSecurity: true);

            Assert.True((await writer.WriteAsync(json)).Delivered);
            Assert.True((await writer.WriteAsync(json)).Delivered);

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT
                  (SELECT COUNT(*) FROM ingest_batch),
                  (SELECT COUNT(*) FROM sql_connection_1min),
                  (SELECT COUNT(*) FROM sql_tempdb_1min),
                  (SELECT COUNT(*) FROM sql_top_query),
                  (SELECT MIN(sql_server_id) FROM sql_connection_1min)
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt32(2));
            Assert.Equal(1, reader.GetInt32(3));
            Assert.Equal(1, reader.GetInt64(4)); // payload 的 999 被 ORIGINAL_LOGIN() 绑定覆盖
        }
        finally
        {
            await ExecuteAsync(master,
                $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END");
        }
    }

    private static async Task ExecuteScriptAsync(string connectionString, string script)
    {
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*(?:--.*)?$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await ExecuteAsync(connectionString, batch);
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    private static string FindWorkspaceRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "SharePointMonitoring.sln"))) return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("找不到 SharePointMonitoring.sln");
    }
}
