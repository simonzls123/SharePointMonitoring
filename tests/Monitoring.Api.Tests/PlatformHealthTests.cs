using System;
using System.Linq;
using System.Threading.Tasks;
using Archive.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Worker.Jobs;
using Xunit;

namespace Monitoring.Api.Tests;

public sealed class PlatformHealthTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public PlatformHealthTests()
    {
        _dbName = $"SPM_Test_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>()
            .UseSqlServer(TestSqlServer.ConnectionString(_dbName))
            .UseSnakeCaseNamingConvention()
            .Options;
    }

    [Fact]
    public async Task PlatformHealthService_StoresNullableOmSnapshot()
    {
        var collected = new DateTime(2026, 10, 17, 12, 10, 0, DateTimeKind.Utc);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var env = new MonitoringEnvironment { Name = "test", Code = "test" };
        db.Environments.Add(env);
        await db.SaveChangesAsync();
        db.ServerNodes.Add(new ServerNode
        {
            EnvironmentId = env.Id, ServerName = "WFE1", MachineName = "WFE1",
            ServerRole = "ARCHIVE", AgentRole = "ARCHIVE", AgentId = "ACCESS-WFE1"
        });
        var node = new ServerNode
        {
            EnvironmentId = env.Id, ServerName = "WFE1", MachineName = "WFE1", ServerRole = "WFE"
        };
        db.ServerNodes.Add(node);
        await db.SaveChangesAsync();

        var service = new PlatformHealthService(db, new SystemClock());
        await service.ApplyAsync(new PlatformHealthRequest(
            "ACCESS-WFE1", "WFE1", "farm-1", collected,
            HealthAnalyzerCriticalCount: 0,
            HealthAnalyzerWarningCount: 2,
            HealthAnalyzerSuccessCount: 50,
            TimerJobFailureCount: 1,
            TimerJobSucceededCount: 4,
            TimerJobHistoryCount: 5,
            WfeServiceHealthy: true,
            SearchServiceHealthy: false,
            DistributedCacheHealthy: true,
            SearchServiceStatus: "Disabled",
            DistributedCacheStatus: "Online",
            Reasons: "OM test"), env.Id, "ACCESS-WFE1");

        var row = await db.SharePointHealthSnapshots.SingleAsync();
        Assert.Equal(node.Id, row.ServerNodeId);
        Assert.Equal(0, row.HealthAnalyzerCriticalCount);
        Assert.Equal(2, row.HealthAnalyzerWarningCount);
        Assert.Equal(1, row.TimerJobFailureCount);
        Assert.False(row.SearchServiceHealthy);
        Assert.Equal("Disabled", row.SearchServiceStatus);
    }

    [Fact]
    public async Task HourlyJob_PrefersOmSnapshotOverLogTextHeuristics()
    {
        var now = new DateTime(2026, 10, 17, 13, 0, 0, DateTimeKind.Utc);
        var hour = now.AddHours(-1);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var env = new MonitoringEnvironment { Name = "test", Code = "test" };
        db.Environments.Add(env);
        await db.SaveChangesAsync();
        var node = new ServerNode
        {
            EnvironmentId = env.Id, ServerName = "WFE1", MachineName = "WFE1", ServerRole = "WFE"
        };
        db.ServerNodes.Add(node);
        await db.SaveChangesAsync();

        db.EventLogRaws.Add(new EventLogRaw
        {
            ServerId = node.Id,
            TimeCreated = hour.AddMinutes(5),
            LogName = "Application",
            EventId = 1,
            Provider = "SharePoint",
            Message = "Health Analyzer found a critical issue",
            LineKey = Guid.NewGuid().ToString("N")
        });
        db.SharePointHealthSnapshots.Add(new SharePointHealthSnapshot
        {
            CollectorId = "ACCESS-WFE1",
            MachineName = "WFE1",
            ServerNodeId = node.Id,
            CollectedAtUtc = hour.AddMinutes(10),
            HealthAnalyzerCriticalCount = 0,
            HealthAnalyzerWarningCount = 0,
            HealthAnalyzerSuccessCount = 53,
            TimerJobFailureCount = 0,
            TimerJobSucceededCount = 10,
            TimerJobHistoryCount = 10,
            WfeServiceHealthy = true,
            SearchServiceHealthy = true,
            DistributedCacheHealthy = true,
            SearchServiceStatus = "Online",
            DistributedCacheStatus = "Online",
            Reasons = "Health Analyzer critical=0"
        });
        await db.SaveChangesAsync();

        await new SharePointHealthHourlyJob().RunAsync(db, now, lookbackHours: 2);
        var row = await db.SharePointHealthHourlies.SingleAsync(x => x.ServerId == node.Id && x.BucketStart == hour);

        Assert.Equal(0, row.HealthAnalyzerCriticalCount);
        Assert.Equal(0, row.TimerJobFailureCount);
        Assert.True(row.SearchServiceHealthy);
        Assert.Equal("HEALTHY", row.Status);
        Assert.DoesNotContain("Critical", row.Reason);
    }

    [Fact]
    public async Task HourlyJob_KeepsStoppedSearchServiceRedWhenOmHasDuplicateOnlineInstance()
    {
        var now = new DateTime(2026, 10, 17, 13, 0, 0, DateTimeKind.Utc);
        var hour = now.AddHours(-1);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var env = new MonitoringEnvironment { Name = "test", Code = "test" };
        db.Environments.Add(env);
        await db.SaveChangesAsync();
        var node = new ServerNode
        {
            EnvironmentId = env.Id, ServerName = "WFE1", MachineName = "WFE1", ServerRole = "WFE"
        };
        db.ServerNodes.Add(node);
        await db.SaveChangesAsync();

        foreach (var (name, status) in new[]
                 {
                     ("W3SVC", "Running"), ("SPTimerV4", "Running"),
                     ("OSearch16", "Stopped"), ("AppFabricCachingService", "Running")
                 })
        {
            db.WindowsServiceStatuses.Add(new WindowsServiceStatusRow
            {
                ServerId = node.Id, CollectTime = hour.AddMinutes(5), ServiceName = name, Status = status
            });
        }
        db.SharePointHealthSnapshots.Add(new SharePointHealthSnapshot
        {
            CollectorId = "ACCESS-WFE1", MachineName = "WFE1", ServerNodeId = node.Id,
            CollectedAtUtc = hour.AddMinutes(10),
            HealthAnalyzerCriticalCount = 0, HealthAnalyzerWarningCount = 0,
            TimerJobFailureCount = 0,
            WfeServiceHealthy = true, SearchServiceHealthy = true, DistributedCacheHealthy = true,
            SearchServiceStatus = "Online", DistributedCacheStatus = "Online"
        });
        await db.SaveChangesAsync();

        await new SharePointHealthHourlyJob().RunAsync(db, now, lookbackHours: 2);
        var row = await db.SharePointHealthHourlies.SingleAsync(x => x.ServerId == node.Id && x.BucketStart == hour);

        Assert.False(row.SearchServiceHealthy);
        Assert.Equal("DEGRADED", row.Status);
        Assert.Contains("Search 服务未运行", row.Reason);
    }

    public void Dispose() => TestSqlServer.DropDatabase(_dbName);
}
