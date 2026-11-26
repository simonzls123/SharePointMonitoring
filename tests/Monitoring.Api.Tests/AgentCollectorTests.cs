using System.Text;
using System.Diagnostics;
using System.Reflection;
using Monitoring.Agent.Collectors;
using Monitoring.Agent.Config;
using Monitoring.Agent.Runtime;
using Monitoring.Agent.Storage;
using Monitoring.Agent.Upload;
using Monitoring.Domain.Collection;
using Monitoring.Domain.Models;

namespace Monitoring.Api.Tests;

public class IisLogReaderTests : IDisposable
{
    private readonly string _file;
    private const string Header = "#Software: IIS\r\n#Fields: date time cs-method cs-host cs-uri-stem sc-status time-taken\r\n";

    public IisLogReaderTests()
    {
        _file = Path.Combine(Path.GetTempPath(), "iislog_" + Guid.NewGuid().ToString("N") + ".log");
        File.WriteAllText(_file,
            Header +
            "2026-05-31 10:00:00 GET sp.local /sites/finance/a.aspx 200 120\r\n" +
            "2026-05-31 10:00:01 GET sp.local /sites/finance/b.aspx 200 80\r\n", Encoding.UTF8);
    }

    [Fact]
    public void ReadBatch_ReadsAllAndAdvancesCursorToEnd()
    {
        var reader = new IisLogReader();
        var result = reader.ReadBatch(_file, 0, 100);
        Assert.Equal(4, result.Lines.Count); // 2 注释/字段 + 2 数据
        Assert.Equal(new FileInfo(_file).Length, result.NewPosition);
        Assert.False(result.RotationDetected);
    }

    [Fact]
    public void ReadBatch_IncrementalReadsOnlyNewLines()
    {
        var reader = new IisLogReader();
        var first = reader.ReadBatch(_file, 0, 100);

        File.AppendAllText(_file, "2026-05-31 10:00:02 GET sp.local /sites/finance/c.aspx 500 4000\r\n", Encoding.UTF8);
        var second = reader.ReadBatch(_file, first.NewPosition, 100);

        Assert.Single(second.Lines);
        Assert.Contains("c.aspx", second.Lines[0]);
    }

    [Fact]
    public void ReadBatch_DetectsRotation()
    {
        var reader = new IisLogReader();
        var result = reader.ReadBatch(_file, 999_999, 100);
        Assert.True(result.RotationDetected);
        Assert.Equal(4, result.Lines.Count);
    }

    [Fact]
    public void ReadBatch_RespectsMaxLines()
    {
        var reader = new IisLogReader();
        var result = reader.ReadBatch(_file, 0, 2);
        Assert.Equal(2, result.Lines.Count);
    }

    [Fact]
    public void ReadBatch_RepeatedImmediately_DrainsFarBeyondOneBatch()
    {
        var large = Path.Combine(Path.GetTempPath(), "iis-drain-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            var body = new StringBuilder(Header);
            for (var i = 0; i < 12_503; i++)
                body.Append("2026-08-06 10:00:00 GET sp.local /sites/finance/").Append(i).Append(".aspx 200 10\r\n");
            File.WriteAllText(large, body.ToString(), Encoding.UTF8);

            var reader = new IisLogReader();
            long position = 0;
            var lines = 0;
            var batches = 0;
            while (position < new FileInfo(large).Length)
            {
                var batch = reader.ReadBatch(large, position, maxLines: 5000);
                Assert.NotEmpty(batch.Lines);
                position = batch.NewPosition;
                lines += batch.Lines.Count;
                batches++;
            }

            Assert.Equal(12_505, lines); // 2 个头行 + 12503 个请求行
            Assert.Equal(3, batches);
            Assert.Equal(new FileInfo(large).Length, position);
        }
        finally { try { File.Delete(large); } catch { } }
    }

    public void Dispose() { try { File.Delete(_file); } catch { } }
}

public class IisLogInitialReadPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "iis-initial-policy-" + Guid.NewGuid().ToString("N"));

    public IisLogInitialReadPolicyTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void AgentOptions_DefaultInitialIisLookback_IsThreeDays()
    {
        Assert.Equal(3, new AgentOptions().InitialIisLookbackDays);
    }

    [Fact]
    public void AgentOptions_DefaultResourceLimits_AreThreeGiBAndTenPercentCpu()
    {
        var limits = new AgentOptions().ResourceLimits;

        Assert.True(limits.Enabled);
        Assert.Equal(3072, limits.MemoryHardLimitMb);
        Assert.Equal(2816, limits.MemorySoftLimitMb);
        Assert.Equal(10, limits.CpuHardLimitPercent);
        Assert.Equal(0, limits.CpuSoftLimitPercent);
        Assert.True(limits.FailStartupIfCannotApply);
        Assert.True(new AgentOptions().AgentSideAggregation);
        Assert.Equal(3, new AgentOptions().InitialUlsLookbackDays);
        Assert.Equal("SqlStoredProcedure", new AgentOptions().IngestTransport);
        Assert.Equal(0, new AgentOptions().SpoolMaxBytes);
        Assert.Equal(5L * 1024 * 1024 * 1024, new AgentOptions().SpoolMinFreeBytes);
        Assert.False(new AgentOptions().CaptureProcessDumpOnAnomaly);
        Assert.Equal(3, new AgentOptions().ProcessDumpMaxPerDay);
    }

    [Fact]
    public void ResourceLimits_ConvertDefaultsToWindowsJobUnits()
    {
        Assert.Equal(1000U, WindowsJobObjectResourceLimiter.ToCpuRate(10));
        Assert.Equal(3UL * 1024 * 1024 * 1024,
            WindowsJobObjectResourceLimiter.ToMemoryLimitBytes(3072));
    }

    [Fact]
    public void SqlUploadClient_ProductionSecurityRequiresIntegratedAuthenticationAndEncryption()
    {
        const string prefix = "Server=sqlmon.contoso.local;Database=SharePointMonitoring;";

        Assert.Throws<InvalidOperationException>(() => new SqlStoredProcedureUploadClient(
            prefix + "User ID=agent;Password=not-used;Encrypt=True;TrustServerCertificate=False", "WFE01"));
        Assert.Throws<InvalidOperationException>(() => new SqlStoredProcedureUploadClient(
            prefix + "Integrated Security=True;Encrypt=False;TrustServerCertificate=False", "WFE01"));
        _ = new SqlStoredProcedureUploadClient(
            prefix + "Integrated Security=True;Encrypt=True;TrustServerCertificate=True", "WFE01");
        _ = new SqlStoredProcedureUploadClient(
            prefix + "Integrated Security=True;Encrypt=True;TrustServerCertificate=False", "WFE01");
    }

    [Theory]
    [InlineData(0, 3072)]
    [InlineData(101, 3072)]
    [InlineData(10, 127)]
    public void ResourceLimits_RejectInvalidEnabledValues(int cpuPercent, int memoryMb)
    {
        var limits = new AgentResourceLimitOptions
        {
            Enabled = true,
            CpuHardLimitPercent = cpuPercent,
            MemoryHardLimitMb = memoryMb
        };

        Assert.Throws<InvalidOperationException>(limits.Validate);
    }

    [Fact]
    public void ResourceLimits_CpuSampling_IsNormalizedAcrossLogicalProcessors()
    {
        var cpu = AgentResourceLimitService.CalculateCpuPercent(
            TimeSpan.FromSeconds(0.8),
            TimeSpan.FromSeconds(1),
            processorCount: 8);

        Assert.Equal(10, cpu, precision: 3);
    }

    [Fact]
    public void ProcessEvidence_EnrichmentDoesNotDropRows()
    {
        var method = typeof(PerfCounterCollector).GetMethod(
            "EnrichProcessMetadata", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var sample = new ProcessEvidenceSample
        {
            ProcessId = Environment.ProcessId,
            ProcessName = "testhost",
            CpuPercent = 1,
            PrivateBytes = 1,
            WorkingSetBytes = 1
        };
        var result = (List<ProcessEvidenceSample>)method!.Invoke(null, new object[]
        {
            new[] { sample }
        })!;
        Assert.Single(result);
        Assert.Equal(Environment.ProcessId, result[0].ProcessId);
    }

    [Fact]
    public void ProcessEvidence_FirstSampleUsesProcessUptimeForNewHighCpuProcess()
    {
        var now = new DateTime(2026, 10, 19, 2, 30, 0, DateTimeKind.Utc);
        var cpu = PerfCounterCollector.CalculateProcessCpuPercent(
            TimeSpan.FromSeconds(40),
            previousCpu: null,
            previousAtUtc: null,
            startedUtc: now.AddSeconds(-10),
            now,
            processorCount: 4);

        Assert.Equal(100, cpu!.Value, precision: 2);
    }

    [Fact]
    public void ProcessEvidence_SubsequentSampleUsesDelta()
    {
        var now = new DateTime(2026, 10, 19, 2, 30, 0, DateTimeKind.Utc);
        var cpu = PerfCounterCollector.CalculateProcessCpuPercent(
            TimeSpan.FromSeconds(20),
            previousCpu: TimeSpan.FromSeconds(16),
            previousAtUtc: now.AddSeconds(-10),
            startedUtc: now.AddMinutes(-5),
            now,
            processorCount: 4);

        Assert.Equal(10, cpu!.Value, precision: 2);
    }

    [Fact]
    public void Select_NewOldFile_StartsAtEnd()
    {
        var now = new DateTime(2026, 8, 6, 12, 0, 0, DateTimeKind.Utc);
        var file = CreateLog("old.log", "old-content\r\n", now.AddDays(-4));

        var selected = IisLogInitialReadPolicy.Select(file, null, now, lookbackDays: 3);

        Assert.True(selected.SkippedHistoricalContent);
        Assert.Equal(new FileInfo(file).Length, selected.Cursor.Position);
        Assert.Equal(now, selected.Cursor.LastReadUtc);
    }

    [Fact]
    public void Select_NewRecentFile_StartsAtBeginning()
    {
        var now = new DateTime(2026, 8, 6, 12, 0, 0, DateTimeKind.Utc);
        var file = CreateLog("recent.log", "recent-content\r\n", now.AddDays(-2));

        var selected = IisLogInitialReadPolicy.Select(file, null, now, lookbackDays: 3);

        Assert.False(selected.SkippedHistoricalContent);
        Assert.Equal(0, selected.Cursor.Position);
    }

    [Fact]
    public void Select_StandardIisFilenameDate_PreventsCopiedOldLogFromBeingReplayed()
    {
        var now = new DateTime(2026, 8, 6, 12, 0, 0, DateTimeKind.Utc);
        // 即使复制动作把文件 LastWriteTime 改成现在，标准 IIS 文件名仍表明它属于 7 月 30 日。
        var file = CreateLog("u_ex260730.log", "copied-old-content\r\n", now);

        var selected = IisLogInitialReadPolicy.Select(file, null, now, lookbackDays: 3);

        Assert.True(selected.SkippedHistoricalContent);
        Assert.Equal(new FileInfo(file).Length, selected.Cursor.Position);
    }

    [Fact]
    public void Select_ExistingCursor_IsNeverRepositioned()
    {
        var now = new DateTime(2026, 8, 6, 12, 0, 0, DateTimeKind.Utc);
        var file = CreateLog("old-with-cursor.log", "old-content\r\n", now.AddDays(-30));
        var existing = new IisLogCursor { LogFile = file, Position = 7, LastReadUtc = now.AddHours(-1) };

        var selected = IisLogInitialReadPolicy.Select(file, existing, now, lookbackDays: 3);

        Assert.False(selected.SkippedHistoricalContent);
        Assert.Same(existing, selected.Cursor);
        Assert.Equal(7, selected.Cursor.Position);
    }

    [Fact]
    public void Select_ZeroLookbackLimit_ReadsOldFileFromBeginning()
    {
        var now = new DateTime(2026, 8, 6, 12, 0, 0, DateTimeKind.Utc);
        var file = CreateLog("unlimited.log", "old-content\r\n", now.AddYears(-1));

        var selected = IisLogInitialReadPolicy.Select(file, null, now, lookbackDays: 0);

        Assert.False(selected.SkippedHistoricalContent);
        Assert.Equal(0, selected.Cursor.Position);
    }

    private string CreateLog(string name, string content, DateTime lastWriteUtc)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content, Encoding.UTF8);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }
}

public class IisLogCollectorTests : IDisposable
{
    private sealed class CapturingClient : IUploadClient
    {
        public string? LastJson;
        public List<string> Jsons { get; } = new();
        public UploadAttemptResult Result = UploadAttemptResult.Success();
        public Task<UploadAttemptResult> SendAsync(string batchJson, CancellationToken ct = default)
        {
            LastJson = batchJson;
            Jsons.Add(batchJson);
            return Task.FromResult(Result);
        }
    }

    private readonly string _file;
    private readonly string _spool;

    public IisLogCollectorTests()
    {
        var id = Guid.NewGuid().ToString("N");
        _file = Path.Combine(Path.GetTempPath(), $"iiscol_{id}.log");
        _spool = Path.Combine(Path.GetTempPath(), $"iisspool_{id}");
        File.WriteAllText(_file,
            "#Fields: date time cs-method cs-host cs-uri-stem cs-username sc-status time-taken\r\n" +
            "2026-05-31 10:00:00 GET sp.local /sites/finance/_api/web domain\\u1 200 1500\r\n", Encoding.UTF8);
    }

    [Fact]
    public async Task CollectOnce_ParsesClassifiesAndUploads()
    {
        var resolver = new SiteResolver(new[]
        {
            new SiteCollectionRef { SiteCollectionId = 7, Host = "sp.local", Path = "/sites/finance", WebApplicationId = 1 }
        });
        var capture = new CapturingClient();
        var uploader = new BatchUploader(capture, new LocalSpoolStore(_spool));
        var collector = new IisLogCollector(resolver, uploader, new AgentOptions
        {
            ServerId = 9,
            SpoolDirectory = _spool,
            AgentSideAggregation = false,
            MaskSensitiveData = true
        });

        var cursor = new IisLogCursor();
        var count = await collector.CollectOnceAsync(_file, cursor);

        Assert.Equal(2, count); // raw 明细 + 全量用户活动 5 分钟聚合
        Assert.NotNull(capture.LastJson);
        Assert.Contains("iis_request", capture.LastJson);
        Assert.Contains("iis_user_5min", capture.LastJson);
        Assert.Contains("RestApi", capture.LastJson);          // /_api/ 识别为 RestApi
        Assert.Contains("\"siteCollectionId\":7", capture.LastJson);
        Assert.DoesNotContain("domain\\u1", capture.LastJson);  // 用户名已脱敏
        Assert.True(cursor.Position > 0);
    }

    [Fact]
    public async Task CollectOnce_AgentAggregation_EmitsSummary_AndOnlyAnomalyDetail()
    {
        // 一条正常页面(200) + 一条错误(500=异常)，同站点同窗口
        var aggFile = Path.Combine(Path.GetTempPath(), $"iisagg_{Guid.NewGuid():N}.log");
        File.WriteAllText(aggFile,
            "#Fields: date time cs-method cs-host cs-uri-stem cs-username sc-status time-taken\r\n" +
            "2026-05-31 10:00:00 GET sp.local /sites/finance/Home.aspx domain\\u1 200 100\r\n" +
            "2026-05-31 10:01:00 GET sp.local /sites/finance/Err.aspx domain\\u2 500 50\r\n", Encoding.UTF8);
        try
        {
            var resolver = new SiteResolver(new[]
            { new SiteCollectionRef { SiteCollectionId = 7, Host = "sp.local", Path = "/sites/finance", WebApplicationId = 1 } });
            var capture = new CapturingClient();
            var uploader = new BatchUploader(capture, new LocalSpoolStore(_spool));
            var collector = new IisLogCollector(resolver, uploader,
                new AgentOptions { ServerId = 9, SpoolDirectory = _spool, AgentSideAggregation = true });

            await collector.CollectOnceAsync(aggFile, new IisLogCursor());

            Assert.NotNull(capture.LastJson);
            Assert.Contains("request_5min", capture.LastJson);     // 正常请求聚合成 summary
            Assert.Contains("iis_request", capture.LastJson);       // 仅异常(500)逐条明细
            Assert.Contains("\"requestCount\":2", capture.LastJson); // summary 含全部 2 条（聚合基于全量）
            Assert.Contains("\"error5xxCount\":1", capture.LastJson);
            Assert.Contains("Err.aspx", capture.LastJson);          // 异常明细含错误 URL
            using var doc = System.Text.Json.JsonDocument.Parse(capture.LastJson!);
            var rawItems = doc.RootElement.GetProperty("items").EnumerateArray()
                .Where(x => x.GetProperty("type").GetString() == "iis_request").ToList();
            Assert.Single(rawItems);                                 // 正常请求没有以 raw 明细上报
            Assert.Contains("Err.aspx", rawItems[0].GetProperty("payload").GetProperty("uriStem").GetString());
            Assert.Contains(doc.RootElement.GetProperty("items").EnumerateArray(),
                x => x.GetProperty("type").GetString() == "iis_user_5min");
        }
        finally { try { File.Delete(aggFile); } catch { } }
    }

    [Fact]
    public async Task CollectRepeatedBatches_HighVolumeCountsEveryLine_AndUsesStableRangeIds()
    {
        var highVolumeFile = Path.Combine(Path.GetTempPath(), $"iis-volume-{Guid.NewGuid():N}.log");
        try
        {
            var text = new StringBuilder("#Fields: date time cs-method cs-host cs-uri-stem cs-username sc-status time-taken\r\n");
            for (var i = 0; i < 12_003; i++)
            {
                text.Append("2026-08-01 10:01:00 GET sp.local /sites/finance/Home.aspx domain\\load.user 200 25\r\n");
            }
            File.WriteAllText(highVolumeFile, text.ToString(), Encoding.UTF8);

            var capture = new CapturingClient();
            var uploader = new BatchUploader(capture, new LocalSpoolStore(_spool));
            var collector = new IisLogCollector(
                new SiteResolver(new[]
                {
                    new SiteCollectionRef { SiteCollectionId = 7, Host = "sp.local", Path = "/sites/finance", WebApplicationId = 1 }
                }),
                uploader,
                new AgentOptions
                {
                    ServerId = 9,
                    SpoolDirectory = _spool,
                    AgentSideAggregation = true,
                    BatchMaxLines = 5000
                });

            var cursor = new IisLogCursor();
            var timer = Stopwatch.StartNew();
            while (cursor.Position < new FileInfo(highVolumeFile).Length)
                await collector.CollectOnceWithResultAsync(highVolumeFile, cursor);
            timer.Stop();

            Assert.Equal(3, capture.Jsons.Count);
            Assert.Equal(new FileInfo(highVolumeFile).Length, cursor.Position);
            var firstIds = capture.Jsons.Select(GetBatchId).ToArray();
            var requestTotal = capture.Jsons.Sum(GetRequestSummaryCount);
            Assert.Equal(12_003, requestTotal);

            // 模拟“中心已收到但游标 checkpoint 前进程退出”：同一字节区间必须生成相同 batchId。
            cursor = new IisLogCursor();
            while (cursor.Position < new FileInfo(highVolumeFile).Length)
                await collector.CollectOnceWithResultAsync(highVolumeFile, cursor);
            Assert.Equal(firstIds, capture.Jsons.Skip(3).Select(GetBatchId).ToArray());

            var rowsPerSecond = 12_003 / Math.Max(0.001, timer.Elapsed.TotalSeconds);
            Console.WriteLine($"HIGH_VOLUME_IIS rows={12_003} batches=3 elapsed_ms={timer.Elapsed.TotalMilliseconds:F1} rows_per_second={rowsPerSecond:F0}");
        }
        finally { try { File.Delete(highVolumeFile); } catch { } }
    }

    private static string GetBatchId(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("batchId").GetString()!;
    }

    private static long GetRequestSummaryCount(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("type").GetString() == "request_5min")
            .Sum(item => item.GetProperty("payload").GetProperty("requestCount").GetInt64());
    }

    [Fact]
    public async Task CollectOnce_WhenUploadAndSpoolFail_DoesNotAdvanceCursor()
    {
        var resolver = new SiteResolver(Array.Empty<SiteCollectionRef>());
        var capture = new CapturingClient
        {
            Result = UploadAttemptResult.Failure(UploadFailureKind.Transient)
        };
        var queue = Path.Combine(_spool, "tiny-queue");
        var spool = new LocalSpoolStore(queue, maxBytes: 1);
        var uploader = new BatchUploader(capture, spool);
        var collector = new IisLogCollector(resolver, uploader,
            new AgentOptions { ServerId = 9, SpoolDirectory = _spool });
        var cursor = new IisLogCursor();

        var result = await collector.CollectOnceWithResultAsync(_file, cursor);

        Assert.False(result.IsDurable);
        Assert.Equal(0, cursor.Position);
        Assert.Equal(0, spool.Count);
    }

    public void Dispose()
    {
        try { File.Delete(_file); } catch { }
        try { Directory.Delete(_spool, true); } catch { }
    }
}

public class BatchUploaderTests : IDisposable
{
    private sealed class ToggleClient : IUploadClient
    {
        public bool Ok;
        public int Sends;
        public UploadFailureKind FailureKind = UploadFailureKind.Transient;
        public Task<UploadAttemptResult> SendAsync(string batchJson, CancellationToken ct = default)
        {
            Sends++;
            return Task.FromResult(Ok
                ? UploadAttemptResult.Success()
                : UploadAttemptResult.Failure(FailureKind));
        }
    }

    private readonly string _spoolDir = Path.Combine(Path.GetTempPath(), "bup_" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Upload_OnFailure_WritesSpool_ThenFlushesWhenRecovered()
    {
        var spool = new LocalSpoolStore(_spoolDir);
        var client = new ToggleClient { Ok = false };
        var uploader = new BatchUploader(client, spool);

        var first = await uploader.UploadAsync("{\"batchId\":\"b1\",\"agentId\":\"WFE01\",\"items\":[]}");
        Assert.Equal(BatchDisposition.SpooledDurably, first.Disposition);
        Assert.Equal(1, spool.Count); // 失败写入 spool

        client.Ok = true;
        await uploader.UploadAsync("{\"batchId\":\"b2\",\"agentId\":\"WFE01\",\"items\":[]}"); // 触发补传 + 当前上传
        Assert.Equal(0, spool.Count); // spool 已补传清空
    }

    [Fact]
    public async Task Spool_NewBatchesAreGzipAndRoundTrip()
    {
        var spool = new LocalSpoolStore(_spoolDir);
        var json = "{\"batchId\":\"gzip1\",\"agentId\":\"WFE01\",\"items\":[{\"type\":\"x\",\"payload\":{\"message\":\""
                   + new string('a', 20_000)
                   + "\"}}]}";

        var file = await spool.WriteAsync(json);

        Assert.EndsWith(".batch.json.gz", file, StringComparison.OrdinalIgnoreCase);
        Assert.True(new FileInfo(file).Length < Encoding.UTF8.GetByteCount(json));
        Assert.Equal(json, await spool.ReadAsync(file));
    }

    [Fact]
    public async Task Upload_OfflineCooldown_SpoolsFollowingBatchesWithoutRepeatedNetworkWait()
    {
        var spool = new LocalSpoolStore(_spoolDir);
        var client = new ToggleClient { Ok = false };
        var uploader = new BatchUploader(client, spool, offlineRetrySeconds: 15);

        await uploader.UploadAsync("{\"batchId\":\"off1\",\"agentId\":\"WFE01\",\"items\":[]}");
        await uploader.UploadAsync("{\"batchId\":\"off2\",\"agentId\":\"WFE01\",\"items\":[]}");

        Assert.Equal(1, client.Sends);
        Assert.Equal(2, spool.Count);
        Assert.All(spool.Pending(), path => Assert.EndsWith(".batch.json.gz", path, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Upload_SpoolFirst_DoesNotWaitForDeliveryAndFlushesWholeBatchLater()
    {
        var spool = new LocalSpoolStore(_spoolDir);
        var client = new ToggleClient { Ok = true };
        var uploader = new BatchUploader(client, spool, spoolBeforeDelivery: true);

        var queued = await uploader.UploadAsync("{\"batchId\":\"sf1\",\"agentId\":\"WFE01\",\"items\":[]}");

        Assert.Equal(BatchDisposition.SpooledDurably, queued.Disposition);
        Assert.Equal(0, client.Sends);
        Assert.Equal(1, spool.Count);

        Assert.Equal(1, await uploader.FlushSpoolAsync(1));
        Assert.Equal(1, client.Sends);
        Assert.Equal(0, spool.Count);
    }

    [Fact]
    public async Task Spool_AtCapacityRejectsNewBatchWithoutDeletingOldest()
    {
        var spool = new LocalSpoolStore(_spoolDir, maxFiles: 1);
        var first = await spool.WriteAsync("{\"batchId\":\"cap1\",\"agentId\":\"WFE01\",\"items\":[]}");

        var error = await Assert.ThrowsAsync<IOException>(() =>
            spool.WriteAsync("{\"batchId\":\"cap2\",\"agentId\":\"WFE01\",\"items\":[]}"));

        Assert.Contains("暂停", error.Message);
        Assert.True(File.Exists(first));
        Assert.Equal(1, spool.Count);
    }

    [Fact]
    public async Task Spool_DynamicDiskReserveStopsBeforeConsumingReservedSpace()
    {
        var spool = new LocalSpoolStore(_spoolDir, minFreeBytes: long.MaxValue);

        var error = await Assert.ThrowsAsync<IOException>(() =>
            spool.WriteAsync("{\"batchId\":\"disk1\",\"agentId\":\"WFE01\",\"items\":[]}"));

        Assert.Contains("动态容量不足", error.Message);
        Assert.Equal(0, spool.Count);
    }

    [Fact]
    public void SqlIngestBatch_ConvertsMixedItemsIntoTypedBulkTables()
    {
        const string json = """
        {
          "batchId":"sql-b1",
          "agentId":"WFE01",
          "items":[
            {"type":"request_5min","payload":{"serverId":9,"bucketStart":"2026-08-06T10:00:00Z","webApplicationId":null,"siteCollectionId":12,"requestType":"Document","requestCount":20,"error4xxCount":2,"error5xxCount":1,"status503Count":1,"avgMs":123.45,"p95Ms":300,"p99Ms":500,"maxMs":900,"bytesSent":10000,"uniqueUserCount":7,"percentileQuality":"Exact"}},
            {"type":"iis_user_5min","payload":{"serverId":9,"bucketStart":"2026-08-06T10:00:00Z","webApplicationId":null,"siteCollectionId":12,"username":"domain\\alice","clientIp":"192.0.2.20","clientFamily":"WindowsWebDAV","clientConfidence":"High","actionGroup":"Read","isWebDav":true,"isAutomation":false,"requestCount":20,"successCount":17,"failureCount":3,"error4xxCount":2,"error5xxCount":1,"webDavOperationCount":20,"writeOperationCount":0,"distinctUriCount":9,"bytesSent":10000,"bytesReceived":100,"firstSeenUtc":"2026-08-06T10:00:01Z","lastSeenUtc":"2026-08-06T10:04:59Z","sampleUri":"/docs/a.docx","sampleUserAgent":"Microsoft-WebDAV-MiniRedir"}},
            {"type":"uls_log","payload":{"serverId":9,"timestamp":"2026-08-06T10:01:00Z","process":"w3wp","product":"SharePoint Foundation","category":"Runtime","level":"Unexpected","correlationId":"abc","message":"demo","serverName":"WFE01","occurrenceCount":3,"lineKey":"uls-key"}}
          ]
        }
        """;

        var batch = SqlIngestBatch.Parse(json);

        Assert.Equal("sql-b1", batch.BatchId);
        Assert.Equal(3, batch.ItemCount);
        Assert.Single(batch.RequestSummaries.Rows.Cast<System.Data.DataRow>());
        Assert.Single(batch.UserActivities.Rows.Cast<System.Data.DataRow>());
        Assert.Single(batch.UlsRows.Rows.Cast<System.Data.DataRow>());
        Assert.Equal(64, Assert.IsType<string>(batch.UserActivities.Rows[0]["group_key"]).Length);
    }

    [Fact]
    public async Task Upload_PermanentFailure_QuarantinesWithoutPoisoningQueue()
    {
        var quarantine = Path.Combine(_spoolDir, "bad");
        var spool = new LocalSpoolStore(_spoolDir, quarantineDirectory: quarantine);
        var client = new ToggleClient { Ok = false, FailureKind = UploadFailureKind.Permanent };
        var uploader = new BatchUploader(client, spool);

        var result = await uploader.UploadAsync(
            "{\"batchId\":\"bad1\",\"agentId\":\"WFE01\",\"items\":[]}");

        Assert.Equal(BatchDisposition.QuarantinedDurably, result.Disposition);
        Assert.Equal(0, spool.Count);
        Assert.Single(Directory.EnumerateFiles(quarantine, "*.bad.json"));
    }

    [Fact]
    public void StorageLayout_MigratesStateAndOnlyQueuesValidLegacyBatches()
    {
        var root = Path.Combine(Path.GetTempPath(), "layout_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "cursors.json"), "{}");
            File.WriteAllText(Path.Combine(root, "sites.json"), "[]");
            File.WriteAllText(Path.Combine(root, "20260801010101000-abc.json"),
                "{\"batchId\":\"legacy\",\"agentId\":\"WFE01\",\"items\":[]}");
            File.WriteAllText(Path.Combine(root, "unknown.json"), "{\"value\":1}");

            var layout = AgentStorageLayout.Initialize(root);
            var spool = new LocalSpoolStore(layout.QueueDirectory,
                quarantineDirectory: layout.QuarantineDirectory);

            Assert.True(File.Exists(layout.IisCursorFile));
            Assert.True(File.Exists(layout.SitesFile));
            Assert.Single(spool.Pending());
            Assert.EndsWith(".batch.json", spool.Pending().Single(), StringComparison.OrdinalIgnoreCase);
            Assert.Single(Directory.EnumerateFiles(layout.QuarantineDirectory, "*.bad.json"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    public void Dispose() { try { Directory.Delete(_spoolDir, true); } catch { } }
}
