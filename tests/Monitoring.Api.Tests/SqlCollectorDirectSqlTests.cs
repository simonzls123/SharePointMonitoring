using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Monitoring.SqlCollector;
using Monitoring.SqlCollector.Config;
using Monitoring.SqlCollector.Sql;

namespace Monitoring.Api.Tests;

public sealed class SqlCollectorAccessFilterTests
{
    [Fact]
    public void DatabaseScopedQueries_FilterWithHasDbAccess()
    {
        var queries = new[]
        {
            SqlQueries.Connections,
            SqlQueries.ActiveRequests,
            SqlQueries.DatabaseSize,
            SqlQueries.FileIo,
            // 2026-09-23：LogUsage 改成按库（性能计数器）后同样必须带 HAS_DBACCESS 口径，
            // 否则会把无权访问的库也采回来（现场要求"只采我有权限的库"）。
            SqlQueries.LogUsage,
            SqlQueries.BackupHistory,
            SqlQueries.TopQueries(20),
            SqlQueries.MissingIndexes,
            SqlQueries.UserDatabases,
            SqlQueries.AccessibleDatabases,
            SqlQueries.AgReplicaStates
        };

        Assert.All(queries, sql => Assert.Contains("HAS_DBACCESS", sql, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("VIEW ANY DATABASE", string.Join('\n', queries), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TopQueries_UsesRecentBoundedCandidateSet()
    {
        var sql = SqlQueries.TopQueries(20);

        Assert.Contains("last_execution_time >= DATEADD(HOUR, -24, SYSUTCDATETIME())", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TOP (400)", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TOP (20)", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SqlCollectorWriter_RejectsInsecureProductionWriteConnections()
    {
        Assert.Throws<InvalidOperationException>(() => new SqlCollectorStoredProcedureWriter(
            "Server=.;Database=SharePointMonitoring;User Id=writer;Password=test;Encrypt=True;TrustServerCertificate=False",
            "SQLCOLLECTOR-4"));
        Assert.Throws<InvalidOperationException>(() => new SqlCollectorStoredProcedureWriter(
            "Server=.;Database=SharePointMonitoring;Integrated Security=True;Encrypt=False;TrustServerCertificate=True",
            "SQLCOLLECTOR-4"));
        _ = new SqlCollectorStoredProcedureWriter(
            "Server=.;Database=SharePointMonitoring;Integrated Security=True;Encrypt=True;TrustServerCertificate=True",
            "SQLCOLLECTOR-4");
    }
}

public sealed class SqlCollectorBatchTests
{
    [Fact]
    public void Parse_ConvertsEverySqlMetricToOneTypedTvpRow()
    {
        var now = DateTime.UtcNow;
        var json = JsonSerializer.Serialize(new
        {
            batchId = "SQL-4-test",
            collectorId = "SQLCOLLECTOR-4",
            items = new object[]
            {
                Item("sql_connection", new { collectTime = now, sqlServerId = 999, databaseName = "DB1", hostName = "APP1", loginName = "domain\\user", programName = "App", status = "sleeping", connectionCount = 2 }),
                Item("sql_request", new { collectTime = now, sqlServerId = 999, databaseName = "DB1", activeRequests = 1, blockedSessions = 0, maxBlockingSeconds = 0, totalCpuMs = 3L, totalElapsedMs = 4L, totalReads = 5L, totalWrites = 6L }),
                Item("sql_wait", new { bucketStart = now, sqlServerId = 999, waitType = "WRITELOG", waitingTasksDelta = 1L, waitTimeMsDelta = 2L, signalWaitTimeMsDelta = 3L }),
                Item("sql_file_io", new { collectTime = now, sqlServerId = 999, databaseName = "DB1", fileType = "ROWS", physicalName = "D:\\DB1.mdf", readLatencyMs = 1.2m, writeLatencyMs = 2.3m, sizeOnDiskBytes = 100L }),
                Item("sql_deadlock", new { eventTime = now, sqlServerId = 999, databaseName = "DB1", victimProcess = 7, application = "App", hostName = "APP1", inputBuffer = "UPDATE T SET C=1" }),
                Item("sql_tempdb", new { collectTime = now, sqlServerId = 999, totalSizeBytes = 100L, usedBytes = 50L, versionStoreBytes = 10L, userObjectsBytes = 20L, internalObjectsBytes = 20L, usedPercent = 50m }),
                Item("sql_backup", new { sqlServerId = 999, databaseName = "DB1", backupStart = now.AddMinutes(-2), backupFinish = now, durationMinutes = 2, type = "D", backupSize = 1000L, compressedSize = (long?)500 }),
                Item("sql_top_query", new { collectTime = now, sqlServerId = 999, queryHash = "0x01", databaseName = "DB1", executionCount = 3L, totalWorkerTimeMs = 4L, totalElapsedTimeMs = 5L, totalLogicalReads = 6L, totalLogicalWrites = 7L, avgWorkerTimeMs = 1L, avgElapsedTimeMs = 2L, sqlText = "SELECT 1", queryPlanXml = "<plan/>" }),
                Item("sql_index_health", new { collectTime = now, sqlServerId = 999, databaseName = "DB1", kind = "Fragmented", objectName = "T", indexName = "IX_T", metric = 42m, detail = "page_count=2000" }),
                Item("sql_ag_replica", new { collectTime = now, sqlServerId = 999, agName = "AG1", replicaServer = "SQL02", databaseName = "DB1", role = "SECONDARY", synchronizationState = "SYNCHRONIZED", synchronizationHealth = "HEALTHY", sendQueueKb = 0L, redoQueueKb = 0L, estimatedDataLossSeconds = (int?)null })
            }
        });

        var batch = SqlCollectorIngestBatch.Parse(json);

        Assert.Equal("SQLCOLLECTOR-4", batch.CollectorId);
        Assert.Equal(10, batch.ItemCount);
        Assert.Equal(1, batch.Connections.Rows.Count);
        Assert.Equal(1, batch.Requests.Rows.Count);
        Assert.Equal(1, batch.Waits.Rows.Count);
        Assert.Equal(1, batch.FileIo.Rows.Count);
        Assert.Equal(1, batch.Deadlocks.Rows.Count);
        Assert.Equal(1, batch.TempDb.Rows.Count);
        Assert.Equal(1, batch.Backups.Rows.Count);
        Assert.Equal(1, batch.TopQueries.Rows.Count);
        Assert.Equal(1, batch.IndexHealth.Rows.Count);
        Assert.Equal(1, batch.AgReplicas.Rows.Count);
        Assert.False(batch.Connections.Columns.Contains("sql_server_id")); // 由 SQL 登录绑定注入，不能信任 payload
    }

    private static object Item(string type, object payload) => new { type, payload };
}

public sealed class SqlCollectorFailureIsolationTests
{
    [Fact]
    public async Task CollectOnce_SkipsFailedMetricAndFailedDatabase_ButWritesSuccessfulBatch()
    {
        var options = new SqlCollectorOptions
        {
            SqlServerId = 4,
            BackupEveryNCycles = 1,
            TopQueryEveryNCycles = 1,
            IndexHealthEveryNCycles = 1,
            AgEveryNCycles = 1,
            SpoolDirectory = Path.Combine(Path.GetTempPath(), "spm-sqlcollector-tests", Guid.NewGuid().ToString("N")),
            // 模块默认全关（R1）：本测试显式启用需要验证的采集模块。
            Modules = new Dictionary<string, SqlCollectorModuleOptions>(StringComparer.OrdinalIgnoreCase)
            {
                ["Connections"] = new() { Enabled = true },
                ["ActiveRequests"] = new() { Enabled = true },
                ["FileIo"] = new() { Enabled = true },
                ["WaitStats"] = new() { Enabled = true },
                ["TempDb"] = new() { Enabled = true },
                ["Deadlocks"] = new() { Enabled = true },
                ["BackupHistory"] = new() { Enabled = true },
                ["TopSql"] = new() { Enabled = true },
                ["IndexHealth"] = new() { Enabled = true },
                ["AvailabilityGroup"] = new() { Enabled = true }
            }
        };
        var service = new SqlCollectorService(options, NullLogger<SqlCollectorService>.Instance);
        var executor = new FaultIsolatingExecutor();
        var writer = new CapturingWriter();

        await service.CollectOnceAsync(executor, writer, CancellationToken.None);

        // R4 三循环：CollectOnceAsync = Core + Diagnostics 两个独立批次。
        Assert.Equal(2, writer.Batches.Count);
        var coreJson = writer.Batches[0];
        var coreBatch = SqlCollectorIngestBatch.Parse(coreJson);
        // R4：Wait 首轮只建基线（不产生伪增量），5 分钟窗口聚合后才有行。
        Assert.Equal(0, coreBatch.Waits.Rows.Count);
        Assert.Equal(1, coreBatch.TempDb.Rows.Count);
        var deadlockRow = Assert.Single(coreBatch.Deadlocks.Rows.Cast<System.Data.DataRow>());
        Assert.Equal("DB2", deadlockRow["database_name"]); // XML currentdb=7 被可访问库映射为名称

        var diagBatch = SqlCollectorIngestBatch.Parse(writer.Batches[1]);
        var indexRow = Assert.Single(diagBatch.IndexHealth.Rows.Cast<System.Data.DataRow>());
        Assert.Equal("DB2", indexRow["database_name"]);
        Assert.Contains(executor.Queries, q => q.StartsWith("USE [DB1]", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(executor.Queries, q => q.StartsWith("USE [DB2]", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class CapturingWriter : ISqlCollectorBatchWriter
    {
        public List<string> Batches { get; } = new();

        public Task<SqlCollectorWriteResult> WriteAsync(string batchJson, CancellationToken ct = default)
        {
            Batches.Add(batchJson);
            return Task.FromResult(SqlCollectorWriteResult.Success());
        }
    }

    private sealed class FaultIsolatingExecutor : ISqlQueryExecutor
    {
        public List<string> Queries { get; } = new();

        public Task<List<IReadOnlyDictionary<string, object?>>> QueryAsync(
            string sql,
            int timeoutSeconds,
            CancellationToken ct = default)
        {
            Queries.Add(sql);
            if (sql == SqlQueries.Connections)
                throw new InvalidOperationException("connection DMV denied");
            if (sql == SqlQueries.WaitStats)
                return Rows(Row(("wait_type", "WRITELOG"), ("waiting_tasks_count", 3L), ("wait_time_ms", 20L), ("signal_wait_time_ms", 2L)));
            if (sql == SqlQueries.TempDbUsage)
                return Rows(Row(("total_pages", 100L), ("unallocated_pages", 40L), ("version_store_pages", 10L), ("user_object_pages", 20L), ("internal_object_pages", 30L)));
            if (sql == SqlQueries.AccessibleDatabases)
                return Rows(Row(("database_id", 1), ("name", "master")), Row(("database_id", 6), ("name", "DB1")), Row(("database_id", 7), ("name", "DB2")));
            if (sql == SqlQueries.Deadlocks)
                return Rows(Row(("deadlock_xml", """
                    <RingBufferTarget>
                      <event name="xml_deadlock_report" timestamp="2026-08-06T10:00:00Z">
                        <data><value><deadlock>
                          <victim-list><victimProcess id="process1" /></victim-list>
                          <process-list><process id="process1" currentdb="7" clientapp="App" hostname="APP1"><inputbuf>UPDATE T SET C=1</inputbuf></process></process-list>
                        </deadlock></value></data>
                      </event>
                    </RingBufferTarget>
                    """)));
            if (sql == SqlQueries.UserDatabases)
                return Rows(Row(("name", "DB1")), Row(("name", "DB2")));
            if (sql.StartsWith("USE [DB1]", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("DB1 database state denied");
            if (sql.StartsWith("USE [DB2]", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("dm_db_index_physical_stats", StringComparison.OrdinalIgnoreCase))
                return Rows(Row(("object_name", "Documents"), ("index_name", "IX_Documents"), ("fragmentation_pct", 35.5), ("page_count", 2000L)));
            return Rows();
        }

        private static IReadOnlyDictionary<string, object?> Row(params (string Key, object? Value)[] values)
            => values.ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);

        private static Task<List<IReadOnlyDictionary<string, object?>>> Rows(params IReadOnlyDictionary<string, object?>[] rows)
            => Task.FromResult(rows.ToList());
    }
}

public sealed class SqlCollectorWaitBucketTests
{
    [Fact]
    public void AlignToBucket_AlignsUtcToFiveMinuteBoundary()
    {
        // AC-14：五分钟窗口起点必须对齐 UTC 5 分钟边界（总 PRD v2 12.2），
        // 而非从进程首次采样时刻起算（否则不同实例窗口错位、SQL 无法对齐聚合）。
        var method = typeof(SqlCollectorService).GetMethod(
            "AlignToBucket",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);

        var input = new DateTime(2026, 5, 31, 10, 2, 37, DateTimeKind.Utc);
        var aligned = (DateTime)method!.Invoke(null, new object[] { input, 300 })!;
        Assert.Equal(new DateTime(2026, 5, 31, 10, 0, 0, DateTimeKind.Utc), aligned);

        var onBoundary = new DateTime(2026, 5, 31, 10, 5, 0, DateTimeKind.Utc);
        Assert.Equal(onBoundary, (DateTime)method.Invoke(null, new object[] { onBoundary, 300 })!);
    }
}

public sealed class SqlCollectorDirectSqlScriptTests
{
    /// <summary>
    /// 现场缺陷（2026-09-23）：`SqlCollectorStoredProcedureWriter` 解析了 sql_database_log，
    /// 却没有把 @database_logs 传给入库存储过程 → 日志使用率数据被静默丢弃
    /// （sql_database_log_1min 一行没有，SQL_LOG_USAGE 规则永远不评估）。
    /// 这类"写入端与存储过程参数漂移"单元测试抓不到，所以这里直接把两边的集合拉出来比对。
    /// </summary>
    [Fact]
    public void Writer_PassesExactlyTheTvpsDeclaredByIngestProcedure()
    {
        var root = FindWorkspaceRoot();

        // 1) 存储过程声明了哪些 TVP 参数（取最新一版定义）
        var sqlFile = Path.Combine(root, "sql", "44_sqlcollector_backup_idempotent.sql");
        Assert.True(File.Exists(sqlFile), $"找不到 {sqlFile}");
        var sql = File.ReadAllText(sqlFile);
        var procStart = sql.IndexOf("CREATE OR ALTER PROCEDURE [ingest].[usp_ingest_sql_collector_batch_v1]", StringComparison.OrdinalIgnoreCase);
        Assert.True(procStart >= 0, "sql\\44 里没有 usp_ingest_sql_collector_batch_v1 定义");
        var declared = System.Text.RegularExpressions.Regex
            .Matches(sql.Substring(procStart), @"(@[a-z_]+)\s+\[ingest\]\.\[([A-Za-z0-9_]+)\]\s+READONLY")
            .Select(m => (Param: m.Groups[1].Value, TypeName: "ingest." + m.Groups[2].Value))
            .ToHashSet();
        Assert.NotEmpty(declared);

        // 2) 写入端实际传了哪些（源码比对，避免"新增了 TVP 却忘了传"）
        var writerSource = File.ReadAllText(Path.Combine(root, "src", "Monitoring.SqlCollector", "Sql", "SqlCollectorStoredProcedureWriter.cs"));
        var passed = System.Text.RegularExpressions.Regex
            .Matches(writerSource, @"AddTvp\(command,\s*""(@[a-z_]+)"",\s*""(ingest\.[A-Za-z0-9_]+)""")
            .Select(m => (Param: m.Groups[1].Value, TypeName: m.Groups[2].Value))
            .ToHashSet();
        Assert.NotEmpty(passed);

        var missing = declared.Except(passed).ToList();
        // sql_perf 由独立的 ingest.usp_ingest_sql_perf_v1 接收，不属于主批过程的 TVP 集合。
        var extra = passed.Except(declared)
            .Where(x => !x.Param.Equals("@sql_perf", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.True(missing.Count == 0,
            "写入端漏传了存储过程声明的参数（数据会被静默丢弃）：" + string.Join(", ", missing.Select(m => m.Param)));
        Assert.True(extra.Count == 0,
            "写入端传了存储过程没有的参数：" + string.Join(", ", extra.Select(m => m.Param)));
    }

    [Fact]
    public void DirectIngestScript_UsesBoundIdentityAndDoesNotGrantTableWriterRoles()
    {
        var root = FindWorkspaceRoot();
        var sql = File.ReadAllText(Path.Combine(root, "sql", "27_sqlcollector_direct_sql_ingest.sql"));
        var grant = File.ReadAllText(Path.Combine(root, "scripts", "Grant-SqlCollector.ps1"));

        Assert.Contains("ORIGINAL_LOGIN()", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("usp_ingest_sql_collector_batch_v1", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("monitoring_sql_collector_ingest", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALTER ROLE [db_datawriter]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT INSERT", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("GRANT VIEW SERVER STATE", grant, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT VIEW ANY DATABASE", grant, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT CONNECT ANY DATABASE", grant, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT VIEW ANY DEFINITION", grant, StringComparison.OrdinalIgnoreCase);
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
