using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Controllers;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Worker.Jobs;
using Xunit;

namespace Monitoring.Api.Tests;

public sealed class CapacityHourlyJobTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public CapacityHourlyJobTests()
    {
        _dbName = $"SPM_Test_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>()
            .UseSqlServer(TestSqlServer.ConnectionString(_dbName))
            .UseSnakeCaseNamingConvention()
            .Options;
    }

    [Fact]
    public async Task CapacityHourlyJob_AggregatesUsersRpsAndErrors()
    {
        var hour = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day,
            DateTime.UtcNow.Hour, 0, 0, DateTimeKind.Utc);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        db.Request5minSummaries.AddRange(
            new Request5minSummary
            {
                BucketStart = hour.AddMinutes(5), ServerId = 7, RequestType = "Page",
                RequestCount = 600, P95Ms = 900, P99Ms = 1500, Error4xxCount = 2,
                Error5xxCount = 1, Status503Count = 0, BytesSent = 1000
            },
            new Request5minSummary
            {
                BucketStart = hour.AddMinutes(10), ServerId = 7, RequestType = "Static",
                RequestCount = 300, P95Ms = 100, P99Ms = 200, BytesSent = 500
            });
        db.IisUserActivities.AddRange(
            new IisUserActivity5min
            {
                GroupKey = Guid.NewGuid().ToString("N"), BucketStart = hour.AddMinutes(5), ServerId = 7,
                Username = "alice", ClientIp = "192.0.2.17", ClientFamily = "Browser",
                ClientConfidence = "High", ActionGroup = "PageView", RequestCount = 600,
                SuccessCount = 599, FailureCount = 1, Error5xxCount = 1,
                DistinctUriCount = 5, BytesReceived = 200, FirstSeenUtc = hour,
                LastSeenUtc = hour.AddMinutes(5)
            },
            new IisUserActivity5min
            {
                GroupKey = Guid.NewGuid().ToString("N"), BucketStart = hour.AddMinutes(10), ServerId = 7,
                Username = "bob", ClientIp = "192.0.2.21", ClientFamily = "WindowsWebDav",
                ClientConfidence = "High", ActionGroup = "WebDavRead", RequestCount = 300,
                SuccessCount = 300, IsWebDav = true, WebDavOperationCount = 300,
                DistinctUriCount = 3, BytesReceived = 300, FirstSeenUtc = hour,
                LastSeenUtc = hour.AddMinutes(10)
            });
        db.RequestQuality5mins.Add(new RequestQuality5min
        {
            BucketStart = hour.AddMinutes(5), ServerId = 7, RequestType = "Page",
            RequestCount = 600, DynamicRequestCount = 600, StaticRequestCount = 0,
            Auth401Count = 2, AvgMs = 500, P50Ms = 450, P75Ms = 700, P95Ms = 900, P99Ms = 1500,
            MaxMs = 1800, Slow1sCount = 1, Slow3sCount = 0, Slow5sCount = 0,
            FileSizeSmallCount = 590, FileSize1To10MbCount = 10, FileSize10To100MbCount = 0,
            FileSizeOver100MbCount = 0, PercentileQuality = "Exact"
        });
        await db.SaveChangesAsync();

        var count = await new CapacityHourlyJob().RunAsync(db, hour.AddHours(1));
        var row = await db.CapacityHourlies.SingleAsync(x => x.ServerId == 7 && x.BucketStart == hour);

        Assert.Equal(1, count);
        Assert.Equal(2, row.ActiveUserCount);
        Assert.Equal(1, row.PeakActiveUsers5m);
        Assert.Equal(900, row.RequestCount);
        Assert.Equal(600, row.DynamicRequestCount);
        Assert.Equal(2m, row.PeakRps);
        Assert.Equal(2, row.Error4xxCount);
        Assert.Equal(1, row.Error5xxCount);
        Assert.Equal(1500, row.BytesSent);
        Assert.Equal(500, row.BytesReceived);
        Assert.Equal(300, row.WebDavOperationCount);
        Assert.Equal(450, row.P50Ms);
        Assert.Equal(700, row.P75Ms);
        Assert.Equal(1, row.Slow1sCount);
        Assert.Equal(2, row.Auth401Count);
        Assert.Equal(590, row.FileSizeSmallCount);
        Assert.Equal(10, row.FileSize1To10MbCount);
    }

    [Fact]
    public async Task ServerPerfHourlyJob_AggregatesPercentiles()
    {
        var hour = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day,
            DateTime.UtcNow.Hour, 0, 0, DateTimeKind.Utc);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        db.ServerPerfs.AddRange(
            new ServerPerf1min
            {
                CollectTime = hour.AddMinutes(1), ServerId = 7, CpuPercent = 10,
                ProcessorQueueLength = 1, MemoryAvailableMb = 1000,
                MemoryAvailablePercent = 50, DiskFreePercentMin = 40,
                IisCurrentConnections = 10, AspnetRequestsQueued = 0,
                AspnetRequestWaitTimeMs = 20
            },
            new ServerPerf1min
            {
                CollectTime = hour.AddMinutes(2), ServerId = 7, CpuPercent = 50,
                ProcessorQueueLength = 5, MemoryAvailableMb = 800,
                MemoryAvailablePercent = 40, DiskFreePercentMin = 35,
                IisCurrentConnections = 20, AspnetRequestsQueued = 10,
                AspnetRequestWaitTimeMs = 80
            });
        db.ServerPerfDetails.AddRange(
            new ServerPerfDetail1min
            {
                CollectTime = hour.AddMinutes(1), ServerId = 7, DiskReadLatencyMs = 2,
                DiskWriteLatencyMs = 4, DiskReadIops = 100, DiskWriteIops = 50,
                NicUtilizationPercent = 10, AspnetRequestsPerSec = 8,
                AspnetRequestsExecuting = 1, AspnetRequestsRejectedDelta = 0,
                GcTimePercent = 1, PagesPerSec = 0.2m
            },
            new ServerPerfDetail1min
            {
                CollectTime = hour.AddMinutes(2), ServerId = 7, DiskReadLatencyMs = 8,
                DiskWriteLatencyMs = 12, DiskReadIops = 200, DiskWriteIops = 150,
                NicUtilizationPercent = 30, AspnetRequestsPerSec = 12,
                AspnetRequestsExecuting = 4, AspnetRequestsRejectedDelta = 2,
                GcTimePercent = 3, PagesPerSec = 0.4m
            });
        db.W3wpProcesses.AddRange(
            new W3wpProcess1min
            {
                CollectTime = hour.AddMinutes(1), ServerId = 7, AppPoolName = "SharePoint - 80",
                ProcessId = 100, ProcessInstance = "w3wp:100", CpuPercent = 10,
                PrivateBytes = 100 * 1024 * 1024, ThreadCount = 20
            },
            new W3wpProcess1min
            {
                CollectTime = hour.AddMinutes(2), ServerId = 7, AppPoolName = "SharePoint - 80",
                ProcessId = 100, ProcessInstance = "w3wp:100", CpuPercent = 30,
                PrivateBytes = 120 * 1024 * 1024, ThreadCount = 24
            });
        await db.SaveChangesAsync();

        var count = await new ServerPerfHourlyJob().RunAsync(db, hour.AddHours(1));
        var row = await db.ServerPerfHourlies.SingleAsync(x => x.ServerId == 7 && x.BucketStart == hour);

        Assert.Equal(1, count);
        Assert.Equal(2, row.SampleCount);
        Assert.Equal(30m, row.CpuAvg);
        Assert.Equal(50m, row.CpuP95);
        Assert.Equal(50m, row.CpuMax);
        Assert.Equal(800, row.MemoryAvailableMinMb);
        Assert.Equal(35m, row.DiskFreeMinPercent);
        Assert.Equal(10, row.AspnetRequestsQueuedP95);
        Assert.Equal(80, row.AspnetRequestWaitMsP95);
        Assert.Equal(8m, row.DiskReadLatencyMsP95);
        Assert.Equal(12m, row.DiskWriteLatencyMsP95);
        Assert.Equal(150m, row.DiskReadIopsAvg);
        Assert.Equal(30m, row.NicUtilizationPercentP95);
        Assert.Equal(2, row.AspnetRequestsRejectedTotal);
        Assert.Equal(30m, row.W3wpCpuPercentP95);
        Assert.Equal(120L * 1024 * 1024, row.W3wpPrivateBytesMax);
        Assert.Equal(24, row.W3wpThreadsMax);
    }

    [Fact]
    public async Task CapacityHourlyJob_PeakRpsExcludes401UsingQualityDynamicCount()
    {
        var hour = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day,
            DateTime.UtcNow.Hour, 0, 0, DateTimeKind.Utc);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        db.Request5minSummaries.Add(new Request5minSummary
        {
            BucketStart = hour.AddMinutes(5), ServerId = 7, RequestType = "Page",
            RequestCount = 600, P95Ms = 500, P99Ms = 800
        });
        db.RequestQuality5mins.Add(new RequestQuality5min
        {
            BucketStart = hour.AddMinutes(5), ServerId = 7, RequestType = "Page",
            RequestCount = 600, DynamicRequestCount = 300, StaticRequestCount = 0,
            Auth401Count = 300, AvgMs = 200, P50Ms = 150, P75Ms = 250, P95Ms = 500,
            P99Ms = 800, PercentileQuality = "Exact"
        });
        await db.SaveChangesAsync();

        await new CapacityHourlyJob().RunAsync(db, hour.AddHours(1));
        var row = await db.CapacityHourlies.SingleAsync(x => x.ServerId == 7 && x.BucketStart == hour);

        Assert.Equal(1m, row.PeakRps);
        Assert.Equal(300, row.Auth401Count);
    }

    [Fact]
    public async Task CapacityController_ReturnsEmptyHourlyAndServerPerfResponses()
    {
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var controller = new CapacityController(db);

        Assert.IsType<OkObjectResult>(await controller.Hourly(24, null));
        Assert.IsType<OkObjectResult>(await controller.ServerPerfHourly(24, null));
        Assert.IsType<OkObjectResult>(await controller.Estimate());
    }

    [Fact]
    public async Task CapacityScreening_AdditionalUsersUsesTwentyThousandCurrentBaseline()
    {
        var now = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);
        var capacity = new List<CapacityHourly>();
        var perf = new List<ServerPerfHourly>();
        var sqlPerf = new List<SqlPerfHourly>();
        var rangeEnd = now.Date.AddHours(11);
        var rangeStart = rangeEnd.AddHours(-(8 * 24 - 1));
        for (var i = 0; i < 8 * 24; i++)
        {
            var bucket = rangeStart.AddHours(i);
            capacity.Add(new CapacityHourly
            {
                BucketStart = bucket,
                ServerId = 1,
                PeakActiveUsers5m = 100,
                ActiveUserCount = 500,
                RequestCount = 6000,
                DynamicRequestCount = 6000,
                PeakRps = 20,
                P95Ms = 800,
                P99Ms = 1500
            });
            perf.Add(new ServerPerfHourly
            {
                BucketStart = bucket,
                ServerId = 1,
                SampleCount = 60,
                CpuP95 = 30,
                ProcessorQueueP95 = 0.5m,
                MemoryAvailableAvgPercent = 60,
                DiskFreeMinPercent = 70,
                AspnetRequestsQueuedP95 = 0,
                AspnetRequestWaitMsP95 = 100
            });
            sqlPerf.Add(new SqlPerfHourly
            {
                BucketStart = bucket, SqlServerId = 14, SampleCount = 60,
                CpuP95 = 25, BatchRequestsP95 = 100, PageLifeExpectancyMinSec = 5000
            });
        }

        var result = CapacityScreeningCalculator.Calculate(
            new CapacityScreeningCalculator.Options(20000, 2000, "additional", "registered", 1.2, 7, 20, now),
            capacity,
            perf,
            sqlPerf);

        Assert.Equal("SCREENING_ONLY", result.Status);
        Assert.Equal(22000, result.TargetTotalUsers);
        Assert.Equal(2000, result.AdditionalUsers);
        Assert.Equal(110, result.TargetConcurrentUsers);
        Assert.Equal(26.4m, result.TargetRps);
        Assert.Equal(33333, result.SafeTotalUsers);
        Assert.Equal(13333, result.AdditionalUserHeadroom);
        Assert.Equal("WFE", result.LimitingLayer);
        Assert.Equal("Low", result.Confidence);
    }

    [Fact]
    public void CapacityScreening_TestFarmSampleReturnsUnknownInsteadOfPlausibleCapacity()
    {
        var now = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);
        var result = CapacityScreeningCalculator.Calculate(
            new CapacityScreeningCalculator.Options(20000, 5000, "additional", "registered", 1.2, 7, 20, now),
            new[]
            {
                new CapacityHourly
                {
                    BucketStart = now.AddHours(-1), ServerId = 1, PeakActiveUsers5m = 1,
                    RequestCount = 10, DynamicRequestCount = 10, PeakRps = 0.05m
                }
            },
            Array.Empty<ServerPerfHourly>());

        Assert.Equal("UNKNOWN", result.Status);
        Assert.Equal("INSUFFICIENT_BASELINE", result.ReasonCode);
        Assert.Null(result.SafeTotalUsers);
        Assert.Null(result.AdditionalUserHeadroom);
        Assert.Null(result.TargetConcurrentUsers);
        Assert.Null(result.TargetRps);
        Assert.Contains("历史跨度", result.Reason);
        Assert.Contains("峰值仅", result.Reason);
        Assert.Equal("Low", result.Confidence);
    }

    [Fact]
    public void CapacityScreening_TotalModeDoesNotTreatTotalAsAdditional()
    {
        var now = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);
        var rangeEnd = now.Date.AddHours(11);
        var rangeStart = rangeEnd.AddHours(-(7 * 24 - 1));
        var rows = Enumerable.Range(0, 7 * 24)
            .Select(i => new CapacityHourly
            {
                BucketStart = rangeStart.AddHours(i), ServerId = 1,
                PeakActiveUsers5m = 100, RequestCount = 6000, DynamicRequestCount = 6000, PeakRps = 20
            })
            .ToList();
        var perf = rows.Select(x => new ServerPerfHourly
        {
            BucketStart = x.BucketStart, ServerId = 1, SampleCount = 60,
            CpuP95 = 30, ProcessorQueueP95 = 0.5m, MemoryAvailableAvgPercent = 60,
            DiskFreeMinPercent = 70
        }).ToList();
        var sqlPerf = rows.Select(x => new SqlPerfHourly
        {
            BucketStart = x.BucketStart, SqlServerId = 14, SampleCount = 60, CpuP95 = 25
        }).ToList();

        var result = CapacityScreeningCalculator.Calculate(
            new CapacityScreeningCalculator.Options(20000, 25000, "total", "registered", 1.2, 7, 20, now),
            rows,
            perf,
            sqlPerf);

        Assert.Equal(25000, result.TargetTotalUsers);
        Assert.Equal(5000, result.AdditionalUsers);
        Assert.Equal("SCREENING_ONLY", result.Status);
    }

    [Fact]
    public async Task CapacityHourlyJob_RunRangeOnlyRecomputesRequestedHours()
    {
        var day = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        db.Request5minSummaries.AddRange(
            new Request5minSummary
            {
                BucketStart = day.AddHours(1), ServerId = 7, RequestType = "Page",
                RequestCount = 300, P95Ms = 100
            },
            new Request5minSummary
            {
                BucketStart = day.AddDays(1).AddHours(1), ServerId = 7, RequestType = "Page",
                RequestCount = 600, P95Ms = 200
            });
        db.CapacityHourlies.Add(new CapacityHourly
        {
            BucketStart = day.AddHours(1), ServerId = 7, PeakActiveUsers5m = 9, RequestCount = 999
        });
        await db.SaveChangesAsync();

        await new CapacityHourlyJob().RunRangeAsync(db, day, day.AddHours(3));

        Assert.Equal(1, await db.CapacityHourlies.CountAsync(x => x.BucketStart == day.AddHours(1)));
        Assert.DoesNotContain(await db.CapacityHourlies.ToListAsync(), x => x.BucketStart == day.AddDays(1).AddHours(1));
        var first = await db.CapacityHourlies.SingleAsync(x => x.BucketStart == day.AddHours(1));
        Assert.Equal(300, first.RequestCount);
        Assert.Equal(1m, first.PeakRps);
    }

    [Fact]
    public async Task SqlPerfHourlyJob_AggregatesCapacityCounters()
    {
        var hour = new DateTime(2026, 10, 17, 8, 0, 0, DateTimeKind.Utc);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        db.SqlPerfs.AddRange(
            new SqlPerf1min
            {
                CollectTime = hour.AddMinutes(1), SqlServerId = 14, CpuPercent = 20,
                MemoryUsedMb = 4096, BatchRequestsPerSec = 100, TransactionsPerSec = 20,
                BufferCacheHitRatio = 99, PageLifeExpectancySec = 5000,
                UserConnections = 50, LockWaitsPerSec = 1, LatchWaitsPerSec = 2
            },
            new SqlPerf1min
            {
                CollectTime = hour.AddMinutes(2), SqlServerId = 14, CpuPercent = 60,
                MemoryUsedMb = 4096, BatchRequestsPerSec = 300, TransactionsPerSec = 40,
                BufferCacheHitRatio = 97, PageLifeExpectancySec = 3000,
                UserConnections = 70, LockWaitsPerSec = 5, LatchWaitsPerSec = 6
            });
        await db.SaveChangesAsync();

        var count = await new SqlPerfHourlyJob().RunAsync(db, hour.AddHours(1));
        var row = await db.SqlPerfHourlies.SingleAsync(x => x.SqlServerId == 14 && x.BucketStart == hour);

        Assert.Equal(1, count);
        Assert.Equal(2, row.SampleCount);
        Assert.Equal(40m, row.CpuAvg);
        Assert.Equal(60m, row.CpuP95);
        Assert.Equal(60m, row.CpuMax);
        Assert.Equal(300m, row.BatchRequestsP95);
        Assert.Equal(3000, row.PageLifeExpectancyMinSec);
        Assert.Equal(70, row.UserConnectionsPeak);
        Assert.Equal(5m, row.LockWaitsP95);
    }

    public void Dispose() => TestSqlServer.DropDatabase(_dbName);
}
