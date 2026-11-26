using System.Runtime.Versioning;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Monitoring.Agent.Collectors;
using Monitoring.Api.Contracts;
using Monitoring.Api.Services;
using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;
using Monitoring.Domain.Notifications;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.SqlCollector.Collectors;
using Monitoring.Worker.Jobs;

namespace Monitoring.Api.Tests;

// —— ULS 解析测试 ——
public class UlsLogCollectorTests
{
    [Fact]
    public void ParseLine_ExtractsErrorLevels()
    {
        var line = "06/01/2026 10:15:42.12\tw3wp.exe (0x1234)\t0x5678\tSharePoint Foundation\tWeb Parts\tabcd\tError\tWeb Part 渲染失败\tcorr-abc-123";
        var entry = UlsLogCollector.ParseLine(line);
        Assert.NotNull(entry);
        Assert.Equal("Error", entry!.Level);
        Assert.Equal("Web Parts", entry.Category);
        Assert.Equal("corr-abc-123", entry.CorrelationId);
    }

    [Fact]
    public void ParseLine_SkipsInfoLevel()
    {
        var line = "06/01/2026 10:15:42.12\tw3wp.exe\t0x5678\tSharePoint Foundation\tGeneral\tabcd\tInformation\t一般信息\tcorr-xyz";
        Assert.Null(UlsLogCollector.ParseLine(line));
    }

    [Fact]
    public void ParseLine_SkipsHighByDefault()
    {
        // High 是常规 verbosity 噪声（真实环境占保留量大头），默认级别集已剔除
        var line = "06/01/2026 10:15:42.12\tw3wp.exe\t0x5678\tSharePoint Foundation\tGeneral\tabcd\tHigh\t常规详细\tcorr-h";
        Assert.Null(UlsLogCollector.ParseLine(line));
    }

    [Fact]
    public void ParseLine_KeepsMonitorable()
    {
        // Monitorable 是健康类真信号，默认保留
        var line = "06/01/2026 10:15:42.12\tw3wp.exe\t0x5678\tSharePoint Foundation\tHealth\tabcd\tMonitorable\t健康告警\tcorr-m";
        var entry = UlsLogCollector.ParseLine(line);
        Assert.NotNull(entry);
        Assert.Equal("Monitorable", entry!.Level);
    }

    [Fact]
    public void ParseLine_HonorsCustomLevelSet()
    {
        // 配置临时加回 High（排错场景）后应被采集
        var line = "06/01/2026 10:15:42.12\tw3wp.exe\t0x5678\tSharePoint Foundation\tGeneral\tabcd\tHigh\t排错\tcorr-h";
        var levels = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase) { "High" };
        Assert.NotNull(UlsLogCollector.ParseLine(line, levels));
    }

    [Fact]
    public void ReadIncremental_AggregatesDuplicateMessages()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "uls-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            var line = "06/01/2026 10:15:42.12\tw3wp.exe\t0x5678\tSP Foundation\tWebParts\tabcd\tError\t渲染失败\tcorr-1\n";
            File.WriteAllText(tmp, string.Concat(Enumerable.Repeat(line, 5)));

            var collector = new UlsLogCollector();
            var cursor = new UlsLogCursor();
            var entries = collector.ReadIncremental(tmp, cursor);

            var single = Assert.Single(entries);
            Assert.Equal(5, single.OccurrenceCount);   // 5 条相同消息合并为 1 条计数 5
            Assert.True(cursor.Position > 0);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void ReadIncremental_PartialLineIsNotConsumedOrLost()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "uls-partial-" + Guid.NewGuid().ToString("N") + ".log");
        var complete = "2026-08-06 10:15:42.12\tw3wp.exe\t0x1\tSP Foundation\tWebParts\tabcd\tError\tfirst\tcorr-1\n";
        var partial = "2026-08-06 10:15:43.12\tw3wp.exe\t0x1\tSP Foundation\tWebParts\tabcd\tError\tsecond\tcorr-2";
        try
        {
            File.WriteAllText(tmp, complete + partial, Encoding.UTF8);
            var collector = new UlsLogCollector();
            var cursor = new UlsLogCursor();

            var first = collector.ReadIncrementalWithResult(tmp, cursor, maxLines: 5000);
            Assert.Equal(1, first.LinesRead);
            Assert.Single(first.Entries);
            Assert.True(cursor.Position < new FileInfo(tmp).Length);

            File.AppendAllText(tmp, "\n", Encoding.UTF8);
            var second = collector.ReadIncrementalWithResult(tmp, cursor, maxLines: 5000);
            Assert.Equal(1, second.LinesRead);
            Assert.Equal("second", Assert.Single(second.Entries).Message);
            Assert.Equal(new FileInfo(tmp).Length, cursor.Position);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    [Fact]
    public void ReadIncremental_RepeatedBatchesDrainBeyondBatchSize()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "uls-drain-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            var body = new StringBuilder();
            for (var i = 0; i < 12_003; i++)
            {
                body.Append("2026-08-06 10:15:42.12\tw3wp.exe\t0x1\tSP Foundation\tWebParts\tabcd\tError\tmessage-")
                    .Append(i).Append("\tcorr-").Append(i).Append('\n');
            }
            File.WriteAllText(tmp, body.ToString(), Encoding.UTF8);

            var collector = new UlsLogCollector();
            var cursor = new UlsLogCursor();
            var totalLines = 0;
            var batches = 0;
            while (cursor.Position < new FileInfo(tmp).Length)
            {
                var batch = collector.ReadIncrementalWithResult(tmp, cursor, maxLines: 5000);
                Assert.True(batch.LinesRead > 0);
                totalLines += batch.LinesRead;
                batches++;
            }

            Assert.Equal(12_003, totalLines);
            Assert.Equal(3, batches);
            Assert.Equal(new FileInfo(tmp).Length, cursor.Position);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    [Fact]
    public void InitialReadPolicy_DefaultsToThreeDaysAndPreservesExistingCursor()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "uls-policy-" + Guid.NewGuid().ToString("N") + ".log");
        var now = new DateTime(2026, 8, 6, 12, 0, 0, DateTimeKind.Utc);
        try
        {
            File.WriteAllText(tmp, "old\n", Encoding.UTF8);
            File.SetLastWriteTimeUtc(tmp, now.AddDays(-4));

            var initial = UlsLogInitialReadPolicy.Select(tmp, null, now, lookbackDays: 3);
            Assert.True(initial.SkippedHistoricalContent);
            Assert.Equal(new FileInfo(tmp).Length, initial.Cursor.Position);

            var existing = new UlsLogCursor { LogFile = tmp, Position = 2, LastReadUtc = now.AddHours(-1) };
            var resumed = UlsLogInitialReadPolicy.Select(tmp, existing, now, lookbackDays: 3);
            Assert.Same(existing, resumed.Cursor);
            Assert.False(resumed.SkippedHistoricalContent);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }
}

// —— ULS 降采样聚合 + line_key 去重收敛 ——
public class UlsAggregationTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public UlsAggregationTests()
    {
        _dbName = $"SPM_Test_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>().UseSqlServer(TestSqlServer.ConnectionString(_dbName)).UseSnakeCaseNamingConvention().Options;
    }

    public void Dispose() => TestSqlServer.DropDatabase(_dbName);

    private MonitoringDbContext Db() => new(_options);

    [Fact]
    public async Task UlsAggregation_RawToSummary_GroupsAndCounts()
    {
        var bucket = new DateTime(2026, 6, 14, 3, 5, 0, DateTimeKind.Utc);
        await using (var db = Db())
        {
            await DbSeeder.EnsureCreatedAsync(db);
            // 同一 (桶,server,product,category,level) 3 条，2 个不同 correlation，occurrence_count 合计 5
            db.UlsLogRaws.AddRange(
                new UlsLogRaw { ServerId = 1, Timestamp = bucket.AddSeconds(10), Product = "SharePoint Foundation", Category = "Web Parts", Level = "Unexpected", CorrelationId = "c1", Message = "渲染失败 A", OccurrenceCount = 3, LineKey = "k1" },
                new UlsLogRaw { ServerId = 1, Timestamp = bucket.AddSeconds(40), Product = "SharePoint Foundation", Category = "Web Parts", Level = "Unexpected", CorrelationId = "c1", Message = "渲染失败 B", OccurrenceCount = 1, LineKey = "k2" },
                new UlsLogRaw { ServerId = 1, Timestamp = bucket.AddSeconds(90), Product = "SharePoint Foundation", Category = "Web Parts", Level = "Unexpected", CorrelationId = "c2", Message = "渲染失败 C", OccurrenceCount = 1, LineKey = "k3" });
            await db.SaveChangesAsync();
        }

        await using (var db = Db())
        {
            var built = await new UlsAggregationJob().RunAsync(db, bucket.AddMinutes(3));
            Assert.Equal(1, built);
            var s = await db.UlsLogSummaries.SingleAsync();
            Assert.Equal(bucket, s.BucketStart);            // 对齐 5 分钟桶
            Assert.Equal("SharePoint Foundation", s.Product);
            Assert.Equal("Unexpected", s.Level);
            Assert.Equal(5, s.EventCount);                  // sum(occurrence_count) = 3+1+1
            Assert.Equal(2, s.DistinctCorrelationCount);    // c1,c2
            Assert.False(string.IsNullOrEmpty(s.SampleMessage));
        }
    }

    [Fact]
    public async Task UlsAggregation_IsIdempotent_OnRerun()
    {
        var bucket = new DateTime(2026, 6, 14, 4, 0, 0, DateTimeKind.Utc);
        await using var db = Db();
        await DbSeeder.EnsureCreatedAsync(db);
        db.UlsLogRaws.Add(new UlsLogRaw { ServerId = 1, Timestamp = bucket.AddSeconds(5), Product = "P", Category = "C", Level = "Critical", CorrelationId = "x", Message = "m", OccurrenceCount = 1, LineKey = " k" });
        await db.SaveChangesAsync();

        await new UlsAggregationJob().RunAsync(db, bucket.AddMinutes(2));
        await new UlsAggregationJob().RunAsync(db, bucket.AddMinutes(2)); // 重算
        Assert.Equal(1, await db.UlsLogSummaries.CountAsync()); // 窗口幂等：不重复
    }

    [Fact]
    public async Task DuplicateLineKey_DoesNotThrow_AfterUniqueIndexRemoved()
    {
        // 回归：line_key 不再是唯一索引（与 SQL Server sql/18 收敛），重复 line_key 不抛异常 → 不会整批 rollback 形成毒批
        await using var db = Db();
        await DbSeeder.EnsureCreatedAsync(db);
        db.UlsLogRaws.Add(new UlsLogRaw { ServerId = 1, Timestamp = DateTime.UtcNow, Level = "Unexpected", LineKey = "dup" });
        await db.SaveChangesAsync();
        db.UlsLogRaws.Add(new UlsLogRaw { ServerId = 1, Timestamp = DateTime.UtcNow, Level = "Unexpected", LineKey = "dup" });
        var ex = await Record.ExceptionAsync(() => db.SaveChangesAsync());
        Assert.Null(ex); // 不抛唯一约束冲突
        Assert.Equal(2, await db.UlsLogRaws.CountAsync(x => x.LineKey == "dup"));
    }
}

// —— AppPool 解析测试 ——
[SupportedOSPlatform("windows")]
public class AppPoolCollectorTests
{
    [Fact]
    public void ParseLine_ParsesAppCmdOutput()
    {
        var line = @"APPPOOL ""SharePoint - 80"" (MgdVersion:v4.0,MgdMode:Integrated,state:Started)";
        var status = AppPoolCollector.ParseLine(line);
        Assert.NotNull(status);
        Assert.Equal("SharePoint - 80", status!.Name);
        Assert.Equal("Started", status.State);
    }

    [Fact]
    public void ParseLine_RejectsGarbage() => Assert.Null(AppPoolCollector.ParseLine("not an apppool line"));
}

// —— 死锁解析 ——
public class DeadlockParserTests
{
    [Fact]
    public void Parse_HandlesEmpty() => Assert.Empty(new DeadlockParser().Parse(""));

    [Fact]
    public void Parse_ExtractsDeadlockReport()
    {
        var xml = @"<RingBufferTarget>
  <event name='xml_deadlock_report' timestamp='2026-06-01T10:00:00.123Z'>
    <data name='xml_report'>
      <value>
        <deadlock>
          <victim-list><victimProcess id='process1' /></victim-list>
          <process-list>
            <process id='process1' currentdb='WSS_Content_01' clientapp='.Net SqlClient' hostname='WFE01'>
              <inputbuf>SELECT * FROM Sites</inputbuf>
            </process>
          </process-list>
        </deadlock>
      </value>
    </data>
  </event>
</RingBufferTarget>";

        var events = new DeadlockParser().Parse(xml);
        var ev = Assert.Single(events);
        Assert.Equal("WSS_Content_01", ev.DatabaseName);
        Assert.Equal("WFE01", ev.HostName);
        Assert.Contains("SELECT", ev.InputBuffer);
    }
}

// —— TempDB ——
public class TempDbCalculatorTests
{
    [Fact]
    public void Compute_UsedPercent()
    {
        var calc = new TempDbCalculator();
        var u = calc.Compute(totalPages: 1000, unallocatedPages: 200, versionStorePages: 100, userObjectPages: 500, internalObjectPages: 200);
        Assert.Equal(1000 * 8192L, u.TotalSizeBytes);
        Assert.Equal(800 * 8192L, u.UsedBytes);
        Assert.Equal(80m, u.UsedPercent);
    }
}

// —— 备份历史聚合 ——
public class BackupHistoryAggregatorTests
{
    [Fact]
    public void LatestFullBackupDuration_KeepsLatestPerDb()
    {
        var agg = new BackupHistoryAggregator();
        var t0 = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var records = new[]
        {
            new BackupRecord("DB1", t0.AddDays(-2), t0.AddDays(-2).AddMinutes(20), 20, "D", 1, null),
            new BackupRecord("DB1", t0.AddDays(-1), t0.AddDays(-1).AddMinutes(35), 35, "D", 1, null),  // latest
            new BackupRecord("DB1", t0, t0.AddMinutes(5), 5, "L", 1, null),                          // log, ignored
            new BackupRecord("DB2", t0, t0.AddMinutes(10), 10, "D", 1, null),
        };
        var result = agg.LatestFullBackupDuration(records);
        Assert.Equal(35, result["DB1"]);
        Assert.Equal(10, result["DB2"]);
    }
}

// —— BaselineCalculator ——
public class BaselineCalculatorTests
{
    [Fact]
    public void Compute_GroupsByDowAndHour()
    {
        var calc = new BaselineCalculator();
        var samples = new List<MetricSample>();
        // 周一 10 点 10 个样本(值 100..109)
        var monday = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc); // 2026-06-01 是 Monday
        for (var i = 0; i < 10; i++) samples.Add(new MetricSample(monday.AddMinutes(i), 100 + i));

        var baselines = calc.Compute(samples);
        var b = Assert.Single(baselines);
        Assert.Equal((int)DayOfWeek.Monday, b.DayOfWeek);
        Assert.Equal(10, b.Hour);
        Assert.Equal(10, b.SampleCount);
        Assert.True(b.Median > 0);
    }

    [Fact]
    public void Compute_SkipsBucketsBelowMinimum()
    {
        var calc = new BaselineCalculator();
        var samples = Enumerable.Range(0, 3)
            .Select(i => new MetricSample(new DateTime(2026, 6, 1, 10, i, 0, DateTimeKind.Utc), 100));
        // 只有 3 个样本 < 5 的最小要求
        Assert.Empty(calc.Compute(samples));
    }

    [Fact]
    public void ExceedsMultiple_RespectsBaseline()
    {
        var calc = new BaselineCalculator();
        var baseline = new TimeOfWeekBaseline(1, 10, Median: 100, P95: 150, SampleCount: 10);
        Assert.True(calc.ExceedsMultiple(250, baseline, 2));
        Assert.False(calc.ExceedsMultiple(150, baseline, 2));
    }
}

// —— NotificationService ——
public class NotificationServiceTests
{
    [Fact]
    public void BuildSubject_ContainsLevel() {
        var n = new AlertNotification { Level = AlertLevel.Red, Environment = "PROD", RuleName = "SQL 阻塞", ObjectName = "WSS_Content_01" };
        Assert.Contains("[Red]", NotificationService.BuildSubject(n));
        Assert.Contains("PROD", NotificationService.BuildSubject(n));
    }

    [Fact]
    public async Task NotifyAsync_RoutesByLevelAndScope()
    {
        var sender = new CapturingEmailSender();
        var opts = new NotificationOptions
        {
            Enabled = true,
            Recipients = new()
            {
                new NotificationRecipient { Email = "dba@x", MinLevel = AlertLevel.Red, ObjectTypeFilter = "DB" },
                new NotificationRecipient { Email = "op@x", MinLevel = AlertLevel.Yellow }
            }
        };
        var svc = new NotificationService(opts, sender);

        await svc.NotifyAsync(new AlertNotification { Level = AlertLevel.Yellow, ObjectType = "Site", RuleName = "Slow", FirstTriggeredUtc = DateTime.UtcNow, LastTriggeredUtc = DateTime.UtcNow });
        // Site/Yellow 只发给 op@x（dba 要求 Red+DB）
        Assert.Single(sender.Sent);
        Assert.Equal("op@x", sender.Sent[0].To);

        sender.Sent.Clear();
        await svc.NotifyAsync(new AlertNotification { Level = AlertLevel.Red, ObjectType = "DB", ObjectName = "WSS_Content_01", RuleName = "Block", FirstTriggeredUtc = DateTime.UtcNow, LastTriggeredUtc = DateTime.UtcNow });
        // Red/DB 发给 dba 和 op
        Assert.Equal(2, sender.Sent.Count);
    }

    [Fact]
    public async Task NotifyAsync_DisabledNoOp()
    {
        var sender = new CapturingEmailSender();
        var svc = new NotificationService(new NotificationOptions { Enabled = false }, sender);
        await svc.NotifyAsync(new AlertNotification { Level = AlertLevel.Red });
        Assert.Empty(sender.Sent);
    }
}

// —— Worker Jobs: Baseline + Retention ——
public class WorkerJobsExtendedTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public WorkerJobsExtendedTests()
    {
        _dbName = $"SPM_Test_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>().UseSqlServer(TestSqlServer.ConnectionString(_dbName)).UseSnakeCaseNamingConvention().Options;
    }

    [Fact]
    public async Task BaselineCalculationJob_GeneratesBaselines()
    {
        await using (var db = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
            await DbSeeder.SeedDemoAsync(db, new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc));

            // 写 30 天 server_perf 数据，10 个时间点同一时段
            var monday = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < 30; i++)
            {
                db.ServerPerfs.Add(new ServerPerf1min
                {
                    CollectTime = monday.AddDays(-i),
                    ServerId = 1,
                    IisCurrentConnections = 100 + i,
                    AspnetRequestsQueued = i,
                    CpuPercent = 50,
                    ProcessorQueueLength = 1,
                    MemoryAvailableMb = 1024,
                    MemoryAvailablePercent = 50,
                    DiskFreePercentMin = 50
                });
            }
            await db.SaveChangesAsync();
        }

        await using (var db = new MonitoringDbContext(_options))
        {
            var n = await new BaselineCalculationJob().RunAsync(db, new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc));
            Assert.True(n > 0);
        }

        await using (var db = new MonitoringDbContext(_options))
        {
            var baselines = await db.MetricBaselines.Where(b => b.MetricName == "iis_current_connections").ToListAsync();
            Assert.NotEmpty(baselines);
            Assert.All(baselines, b => Assert.True(b.SampleCount >= 5));
        }
    }

    [Fact]
    public async Task DataRetentionJob_DeletesOldRows()
    {
        var now = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var db = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
            db.IisRequestRaws.AddRange(
                // 正常行 50 天前：超过正常 6h 保留 → 清理
                new IisRequestRaw { ServerId = 1, RequestTime = now.AddDays(-50), UriStem = "/old.aspx", IsAnomaly = false, LineKey = "old1" },
                // 异常行 15 天前：未超异常 30d 保留 → 保留
                new IisRequestRaw { ServerId = 1, RequestTime = now.AddDays(-15), UriStem = "/err.aspx", StatusCode = 500, IsAnomaly = true, LineKey = "new1" });
            await db.SaveChangesAsync();
        }

        await using (var db = new MonitoringDbContext(_options))
        {
            var report = await new DataRetentionJob(new RetentionOptions { IisRequestRawDays = 30, IisRequestRawNormalHours = 6 }).RunAsync(db, now);
            Assert.True(report.Deleted["iis_request_raw"] >= 1);
        }

        await using (var db = new MonitoringDbContext(_options))
        {
            Assert.Equal(1, await db.IisRequestRaws.CountAsync()); // 异常行保留, 旧正常行清理
        }
    }

    [Fact]
    public async Task Retention_IisRaw_TieredByAnomaly()
    {
        var now = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        await using (var db = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
            db.IisRequestRaws.AddRange(
                // 正常行：8 小时前（超过 6h 正常保留）→ 应删
                new IisRequestRaw { ServerId = 1, RequestTime = now.AddHours(-8), UriStem = "/a.aspx", StatusCode = 200, IsAnomaly = false, LineKey = "n-old" },
                // 正常行：1 小时前（未超 6h）→ 保留
                new IisRequestRaw { ServerId = 1, RequestTime = now.AddHours(-1), UriStem = "/b.aspx", StatusCode = 200, IsAnomaly = false, LineKey = "n-new" },
                // 异常行：8 小时前（远未超 30d 异常保留）→ 保留
                new IisRequestRaw { ServerId = 1, RequestTime = now.AddHours(-8), UriStem = "/slow.aspx", StatusCode = 500, IsAnomaly = true, LineKey = "a-recent" },
                // 异常行：40 天前（超过 30d）→ 应删
                new IisRequestRaw { ServerId = 1, RequestTime = now.AddDays(-40), UriStem = "/old-err.aspx", StatusCode = 500, IsAnomaly = true, LineKey = "a-old" });
            await db.SaveChangesAsync();
        }

        await using (var db = new MonitoringDbContext(_options))
            await new DataRetentionJob(new RetentionOptions { IisRequestRawNormalHours = 6, IisRequestRawDays = 30 }).RunAsync(db, now);

        await using (var db = new MonitoringDbContext(_options))
        {
            var keys = await db.IisRequestRaws.Select(r => r.LineKey).ToListAsync();
            Assert.Contains("n-new", keys);      // 近期正常保留
            Assert.Contains("a-recent", keys);   // 近期异常保留
            Assert.DoesNotContain("n-old", keys); // 超 6h 正常清理
            Assert.DoesNotContain("a-old", keys);  // 超 30d 异常清理
        }
    }

    [Fact]
    public async Task SpAudit_IngestAndDedup_ThenQuery()
    {
        await using (var db = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
        }

        // 使用相对当前时间，避免固定日期越过 Overview 的查询窗口后测试随日历失效。
        var occurred = DateTime.UtcNow.AddMinutes(-5);
        IngestBatchRequest Batch(string batchId, string dedup, string evt, string cat) => new(
            batchId, "ARCHIVE-AGENT-01",
            new List<IngestItem>
            {
                new("sp_audit", System.Text.Json.JsonSerializer.SerializeToElement(new {
                    farmId = "F1", siteId = Guid.NewGuid(), eventType = evt, actionCategory = cat,
                    userLogin = "insight\\EXAMPLE", docLocation = "/sites/x/Shared Documents/secret.docx",
                    occurredUtc = occurred, dedupKey = dedup }))
            });

        // 首次入库
        await using (var db = new MonitoringDbContext(_options))
        {
            var r = await new IngestService(db).IngestAsync(Batch("b1", "dk-1", "Delete", "删除"));
            Assert.Equal(1, r.Accepted);
        }
        // 同 DedupKey、不同 batchId → 去重跳过（不重复入库）
        await using (var db = new MonitoringDbContext(_options))
        {
            var r = await new IngestService(db).IngestAsync(Batch("b2", "dk-1", "Delete", "删除"));
            Assert.Equal(0, r.Accepted);
        }

        await using (var db = new MonitoringDbContext(_options))
        {
            Assert.Equal(1, await db.SpAuditEvents.CountAsync());
            var e = await db.SpAuditEvents.FirstAsync();
            Assert.Equal("删除", e.ActionCategory);          // 类别归并正确
            Assert.Equal("insight\\EXAMPLE", e.UserLogin);    // 明文用户名
            Assert.Equal("dk-1", e.DedupKey);

            // 概览聚合：total=1（用 JsonDocument 读，避免 CJK 被转义干扰字符串断言）
            var svc = new SpAuditService(db);
            var doc = System.Text.Json.JsonSerializer.SerializeToDocument(await svc.OverviewAsync(43200));
            Assert.Equal(1, doc.RootElement.GetProperty("total").GetInt32());
            Assert.True(doc.RootElement.GetProperty("sensitive").GetArrayLength() >= 1); // 删除属敏感事件
        }
    }

    [Fact]
    public async Task AgentSummary_Upsert_AccumulatesDistinctFragments_AndDeduplicatesBatchRetry()
    {
        await using (var db = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
        }
        var bucket = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);
        IngestBatchRequest SumBatch(string bid, int count, int p95) => new(
            bid, "WFE01",
            new List<IngestItem>
            {
                new("request_5min", System.Text.Json.JsonSerializer.SerializeToElement(new {
                    bucketStart = bucket, serverId = 9, siteCollectionId = 7L, requestType = "Page",
                    requestCount = count, error4xxCount = 0, error5xxCount = 1, status503Count = 0,
                    avgMs = 120m, p95Ms = p95, p99Ms = 900, maxMs = 1200, bytesSent = 50000L, uniqueUserCount = 20,
                    percentileQuality = "Exact" }))
            });

        await using (var db = new MonitoringDbContext(_options))
            await new IngestService(db).IngestAsync(SumBatch("agg1", 100, 800));
        await using (var db = new MonitoringDbContext(_options))
            await new IngestService(db).IngestAsync(SumBatch("agg2", 150, 850)); // 同窗口另一字节分片
        await using (var db = new MonitoringDbContext(_options))
            await new IngestService(db).IngestAsync(SumBatch("agg2", 150, 850)); // 同 batch 网络重试，必须幂等

        await using (var db = new MonitoringDbContext(_options))
        {
            var rows = await db.Request5minSummaries
                .Where(s => s.ServerId == 9 && s.BucketStart == bucket && s.SiteCollectionId == 7 && s.RequestType == "Page")
                .ToListAsync();
            Assert.Single(rows);
            Assert.Equal(250, rows[0].RequestCount); // 两个不同分片精确累加
            Assert.Equal(2, rows[0].Error5xxCount);
            Assert.Equal(100000, rows[0].BytesSent);
            Assert.Equal(850, rows[0].P95Ms);
            Assert.Equal("Approximate", rows[0].PercentileQuality);
        }
    }

    [Fact]
    public async Task SpViewAccess_UpsertAccumulates_AndHeat()
    {
        await using (var db = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
        }

        var site = Guid.NewGuid();
        var day = DateTime.UtcNow.Date;
        IngestBatchRequest ViewBatch(string bid, string user, string doc, int count) => new(
            bid, "ARCHIVE-AGENT-01",
            new List<IngestItem>
            {
                new("sp_view_access", System.Text.Json.JsonSerializer.SerializeToElement(new {
                    farmId = "F1", siteId = site, userLogin = user, docLocation = doc, itemId = 7,
                    accessDate = day, accessCount = count, firstAtUtc = day.AddHours(9), lastAtUtc = day.AddHours(17) }))
            });

        // 同 (用户,文档,天) 分两批上报 → 累加 5+3=8
        await using (var db = new MonitoringDbContext(_options))
            Assert.Equal(1, (await new IngestService(db).IngestAsync(ViewBatch("v1", "insight\\EXAMPLE", "/sites/x/Shared Documents/财务.xlsx", 5))).Accepted);
        await using (var db = new MonitoringDbContext(_options))
            await new IngestService(db).IngestAsync(ViewBatch("v2", "insight\\EXAMPLE", "/sites/x/Shared Documents/财务.xlsx", 3));
        // 另一用户看同文档 2 次
        await using (var db = new MonitoringDbContext(_options))
            await new IngestService(db).IngestAsync(ViewBatch("v3", "insight\\li", "/sites/x/Shared Documents/财务.xlsx", 2));

        await using (var db = new MonitoringDbContext(_options))
        {
            Assert.Equal(2, await db.SpViewAccesses.CountAsync()); // 两个用户两行，未逐条
            var EXAMPLE = await db.SpViewAccesses.FirstAsync(v => v.UserLogin == "insight\\EXAMPLE");
            Assert.Equal(8, EXAMPLE.AccessCount); // 5+3 累加

            var heat = System.Text.Json.JsonSerializer.SerializeToDocument(await new SpAuditService(db).ViewHeatAsync(43200));
            Assert.Equal(10, heat.RootElement.GetProperty("totalViews").GetInt64()); // 8+2 该文档总访问
            Assert.Equal(2, heat.RootElement.GetProperty("distinctUsers").GetInt32());

            // 文档访问者明细：查"谁看了财务.xlsx"
            var detail = System.Text.Json.JsonSerializer.SerializeToDocument(
                await new SpAuditService(db).ViewDetailAsync("财务", null, 43200, 1, 50));
            Assert.Equal(2, detail.RootElement.GetProperty("total").GetInt32());
        }
    }

    public void Dispose() => TestSqlServer.DropDatabase(_dbName);
}

// —— ReportService ——
public class ReportServiceTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public ReportServiceTests()
    {
        _dbName = $"SPM_Test_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>().UseSqlServer(TestSqlServer.ConnectionString(_dbName)).UseSnakeCaseNamingConvention().Options;
    }

    [Fact]
    public async Task SiteSplitReport_SummarizesByRecommendation()
    {
        var asOf = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        await using (var db = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(db);
            await DbSeeder.SeedBaselineAsync(db);
            await DbSeeder.SeedDemoAsync(db, asOf);
        }

        await using (var db = new MonitoringDbContext(_options))
        {
            var svc = new ReportService(db);
            var rpt = await svc.GetSiteSplitReportAsync();
            var json = System.Text.Json.JsonSerializer.Serialize(rpt);
            Assert.Contains("totalSites", json);
            Assert.Contains("highPriorityCount", json);
            Assert.Contains("byRecommendation", json);
        }
    }

    public void Dispose() => TestSqlServer.DropDatabase(_dbName);
}
