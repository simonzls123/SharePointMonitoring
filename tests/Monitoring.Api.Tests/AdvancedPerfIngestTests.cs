using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Monitoring.Agent.Upload;
using Monitoring.SqlCollector.Sql;

namespace Monitoring.Api.Tests;

public sealed class AdvancedPerfIngestTests
{
    private static readonly string Root = FindWorkspaceRoot();

    [Fact]
    public async Task AdvancedWfeBatch_IsIdempotentAndBindsServer()
    {
        var database = "SPM_Test_AdvancedPerf_" + Guid.NewGuid().ToString("N");
        TestSqlServer.CreateDatabase(database);
        var connectionString = TestSqlServer.ConnectionString(database);
        try
        {
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "01_init_schema_sqlserver.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "26_agent_direct_sql_ingest.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "30_app_pool_recycle_reasons.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "53_wfe_advanced_perf.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "63_disk_and_sql_host_metrics.sql"));

            await ExecuteAsync(connectionString, """
                INSERT INTO environment(name,code,description,is_active)
                VALUES(N'Test',N'TEST',N'advanced perf',1);
                DECLARE @environment_id bigint=SCOPE_IDENTITY();
                INSERT INTO server_node(environment_id,server_name,server_role,agent_id,status,desired_config_version)
                VALUES(@environment_id,N'WFE-ADV',N'WFE',N'WFE-ADV',N'Healthy',0);
                DECLARE @server_id bigint=SCOPE_IDENTITY();
                INSERT INTO agent_sql_principal(principal_name,agent_id,server_node_id,enabled)
                VALUES(ORIGINAL_LOGIN(),N'WFE-ADV',@server_id,1);
                """);

            const string json = """
                {
                  "batchId":"advanced-perf-1",
                  "agentId":"WFE-ADV",
                  "items":[
                    {"type":"server_perf","payload":{"serverId":999,"collectTime":"2026-10-17T12:00:00Z","cpuPercent":20.0,"processorQueueLength":0.2,"memoryAvailableMb":4096,"memoryAvailablePercent":50.0,"diskFreePercentMin":40.0,"iisCurrentConnections":12,"aspnetRequestsQueued":0,"aspnetRequestWaitTimeMs":10}},
                    {"type":"server_perf_detail","payload":{"serverId":999,"collectTime":"2026-10-17T12:00:00Z","diskReadLatencyMs":1.2,"diskWriteLatencyMs":2.3,"diskReadIops":12.5,"diskWriteIops":4.5,"diskQueueLength":0.1,"nicRxBytesPerSec":100000,"nicTxBytesPerSec":200000,"nicUtilizationPercent":3.2,"aspnetRequestsPerSec":8.5,"aspnetRequestsExecuting":1.2,"aspnetRequestsRejectedDelta":0,"gcTimePercent":1.1,"pagesPerSec":0.2,"pageFaultsPerSec":100.0}},
                    {"type":"w3wp_process","payload":{"collectTime":"2026-10-17T12:00:00Z","appPoolName":"SharePoint - 80","processId":4242,"processInstance":"w3wp:4242","cpuPercent":12.5,"privateBytes":104857600,"workingSetBytes":209715200,"threadCount":32,"handleCount":512,"gcTimePercent":0.8}},
                    {"type":"w3wp_process","payload":{"collectTime":"2026-10-17T12:00:00Z","appPoolName":"SecurityTokenServiceApplicationPool","processId":4343,"processInstance":"w3wp:4343","cpuPercent":1.5,"privateBytes":52428800,"workingSetBytes":104857600,"threadCount":18,"handleCount":256,"gcTimePercent":0.2}},
                    {"type":"process_forensics","payload":{"collectTime":"2026-10-17T12:00:00Z","hostCpuPercent":99.0,"triggerReason":"host_cpu=99.0%;top=searchindexer(4242)","processCount":1,"processesJson":"[{\"ProcessId\":4242,\"ProcessName\":\"searchindexer\"}]","primaryProcessId":4242,"primaryProcessName":"searchindexer","primaryExecutablePath":"C:\\\\Program Files\\\\Microsoft\\\\SearchIndexer.exe","primaryCommandLine":"searchindexer.exe /run","primaryCpuPercent":88.5,"primaryPrivateBytes":104857600,"primaryThreadCount":32,"primaryStartUtc":"2026-10-17T11:50:00Z","primaryParentProcessId":1000,"dumpPath":"C:\\\\ProgramData\\\\SharePointMonitoring\\\\Agent\\\\dumps\\\\searchindexer-4242.dmp","dumpBytes":1234567,"dumpStatus":"Captured"}}
                  ]
                }
                """;
            var client = new SqlStoredProcedureUploadClient(
                connectionString, "WFE-ADV", requireSecureTransport: false, requireIntegratedSecurity: false);

            var first = await client.SendAsync(json);
            Assert.True(first.Delivered, first.Detail);
            var second = await client.SendAsync(json);
            Assert.True(second.Delivered, second.Detail);

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT
                  (SELECT COUNT(*) FROM server_perf_detail_1min),
                  (SELECT COUNT(*) FROM w3wp_process_1min),
                  (SELECT MIN(server_id) FROM server_perf_detail_1min),
                  (SELECT MIN(nic_utilization_percent) FROM server_perf_detail_1min),
                  (SELECT COUNT(DISTINCT app_pool_name) FROM w3wp_process_1min),
                  (SELECT MAX(private_bytes) FROM w3wp_process_1min),
                  (SELECT COUNT(*) FROM process_forensics_snapshot),
                  (SELECT MAX(primary_process_name) FROM process_forensics_snapshot)
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(2, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt64(2));
            Assert.Equal(3.2m, reader.GetDecimal(3));
            Assert.Equal(2, reader.GetInt32(4));
            Assert.Equal(104857600L, reader.GetInt64(5));
            Assert.Equal(1, reader.GetInt32(6));
            Assert.Equal("searchindexer", reader.GetString(7));
        }
        finally
        {
            TestSqlServer.DropDatabase(database);
        }
    }

    [Fact]
    public async Task SqlPerformanceBatch_IsIdempotentAndBindsCollectorServer()
    {
        var database = "SPM_Test_SqlPerf_" + Guid.NewGuid().ToString("N");
        TestSqlServer.CreateDatabase(database);
        var connectionString = TestSqlServer.ConnectionString(database);
        try
        {
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "01_init_schema_sqlserver.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "27_sqlcollector_direct_sql_ingest.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "28_agent_module_config.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "31_backup_set_id.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "44_sqlcollector_backup_idempotent.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "55_sql_performance.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "63_disk_and_sql_host_metrics.sql"));
            await ExecuteAsync(connectionString, """
                INSERT INTO environment(name,code,description,is_active)
                VALUES(N'Test',N'TEST',N'sql perf',1);
                DECLARE @environment_id bigint=SCOPE_IDENTITY();
                INSERT INTO server_node(environment_id,server_name,server_role,agent_id,status,desired_config_version)
                VALUES(@environment_id,N'SQL01',N'SQL',N'SQLCOLLECTOR-14',N'Healthy',0);
                DECLARE @server_id bigint=SCOPE_IDENTITY();
                INSERT INTO sql_collector_principal(principal_name,collector_id,server_node_id,enabled)
                VALUES(ORIGINAL_LOGIN(),N'SQLCOLLECTOR-14',@server_id,1);
                """);

            const string json = """
                {
                  "batchId":"sqlperf-1",
                  "collectorId":"SQLCOLLECTOR-14",
                  "items":[
                    {"type":"sql_perf","payload":{"sqlServerId":999,"collectTime":"2026-10-17T12:00:00Z","cpuPercent":42.5,"memoryUsedMb":8192,"batchRequestsPerSec":120.5,"transactionsPerSec":22.5,"compilationsPerSec":3.5,"recompilationsPerSec":0.5,"bufferCacheHitRatio":99.2,"pageLifeExpectancySec":4000,"userConnections":50,"lockWaitsPerSec":1.5,"latchWaitsPerSec":2.5}}
                  ]
                }
                """;
            var writer = new SqlCollectorStoredProcedureWriter(
                connectionString, "SQLCOLLECTOR-14", requireSecureTransport: false, requireIntegratedSecurity: false);
            var first = await writer.WriteAsync(json);
            Assert.True(first.Delivered, first.Detail);
            var second = await writer.WriteAsync(json);
            Assert.True(second.Delivered, second.Detail);

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT COUNT(*), MIN(sql_server_id), MAX(cpu_percent), MAX(batch_requests_per_sec)
                FROM sql_perf_1min
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(1, reader.GetInt64(1));
            Assert.Equal(42.5m, reader.GetDecimal(2));
            Assert.Equal(120.5m, reader.GetDecimal(3));
        }
        finally
        {
            TestSqlServer.DropDatabase(database);
        }
    }

    [Fact]
    public async Task RequestQualityBatch_IsIdempotentAndStoresLatencyBuckets()
    {
        var database = "SPM_Test_RequestQuality_" + Guid.NewGuid().ToString("N");
        TestSqlServer.CreateDatabase(database);
        var connectionString = TestSqlServer.ConnectionString(database);
        try
        {
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "01_init_schema_sqlserver.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "26_agent_direct_sql_ingest.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "30_app_pool_recycle_reasons.sql"));
            await ExecuteScriptAsync(connectionString, Path.Combine(Root, "sql", "56_request_quality.sql"));
            await ExecuteAsync(connectionString, """
                INSERT INTO environment(name,code,description,is_active)
                VALUES(N'Test',N'TEST',N'request quality',1);
                DECLARE @environment_id bigint=SCOPE_IDENTITY();
                INSERT INTO server_node(environment_id,server_name,server_role,agent_id,status,desired_config_version)
                VALUES(@environment_id,N'WFE-Q',N'WFE',N'WFE-Q',N'Healthy',0);
                DECLARE @server_id bigint=SCOPE_IDENTITY();
                INSERT INTO agent_sql_principal(principal_name,agent_id,server_node_id,enabled)
                VALUES(ORIGINAL_LOGIN(),N'WFE-Q',@server_id,1);
                """);

            const string json = """
                {
                  "batchId":"request-quality-1",
                  "agentId":"WFE-Q",
                  "items":[
                    {"type":"server_perf","payload":{"serverId":999,"collectTime":"2026-10-17T12:00:00Z","cpuPercent":20.0,"processorQueueLength":0.2,"memoryAvailableMb":4096,"memoryAvailablePercent":50.0,"diskFreePercentMin":40.0,"iisCurrentConnections":12,"aspnetRequestsQueued":0,"aspnetRequestWaitTimeMs":10}},
                    {"type":"request_quality","payload":{"bucketStart":"2026-10-17T12:00:00Z","webApplicationId":null,"siteCollectionId":null,"requestType":"Page","requestCount":100,"dynamicRequestCount":80,"staticRequestCount":15,"auth401Count":5,"avgMs":250.5,"p50Ms":120,"p75Ms":400,"p95Ms":1200,"p99Ms":2500,"maxMs":5100,"slow1sCount":12,"slow3sCount":4,"slow5sCount":1,"fileSizeSmallCount":80,"fileSize1To10MbCount":15,"fileSize10To100MbCount":4,"fileSizeOver100MbCount":1,"percentileQuality":"Exact"}}
                  ]
                }
                """;
            var client = new SqlStoredProcedureUploadClient(
                connectionString, "WFE-Q", requireSecureTransport: false, requireIntegratedSecurity: false);
            var first = await client.SendAsync(json);
            Assert.True(first.Delivered, first.Detail);
            var second = await client.SendAsync(json);
            Assert.True(second.Delivered, second.Detail);

            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT COUNT(*), MIN(server_id), MAX(p50_ms), MAX(p75_ms), MAX(slow1s_count), MAX(file_size_over_100mb_count)
                FROM request_quality_5min
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(1, reader.GetInt64(1));
            Assert.Equal(120, reader.GetInt32(2));
            Assert.Equal(400, reader.GetInt32(3));
            Assert.Equal(12, reader.GetInt64(4));
            Assert.Equal(1, reader.GetInt64(5));
        }
        finally
        {
            TestSqlServer.DropDatabase(database);
        }
    }

    private static async Task ExecuteScriptAsync(string connectionString, string file)
    {
        var script = await File.ReadAllTextAsync(file);
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*(?:--.*)?$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await ExecuteAsync(connectionString, batch);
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
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SharePointMonitoring.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到 SharePointMonitoring.sln");
    }
}
