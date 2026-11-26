using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Controllers;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit;

namespace Monitoring.Api.Tests;

public sealed class LoadTestResourceCorrelatorTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public LoadTestResourceCorrelatorTests()
    {
        _dbName = $"SPM_Test_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>()
            .UseSqlServer(TestSqlServer.ConnectionString(_dbName))
            .UseSnakeCaseNamingConvention()
            .Options;
    }

    [Fact]
    public async Task CorrelateAsync_UsesHighestPerNodeP95()
    {
        var start = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var wfe1 = new ServerNode { EnvironmentId = 1, ServerName = "WFE1", ServerRole = "WFE" };
        var wfe2 = new ServerNode { EnvironmentId = 1, ServerName = "WFE2", ServerRole = "WFE" };
        var sql1 = new ServerNode { EnvironmentId = 1, ServerName = "SQL1", ServerRole = "SQL" };
        db.ServerNodes.AddRange(wfe1, wfe2, sql1);
        await db.SaveChangesAsync();
        for (var i = 0; i < 20; i++)
        {
            db.ServerPerfs.Add(new ServerPerf1min
            {
                CollectTime = start.AddSeconds(i * 3), ServerId = wfe1.Id, CpuPercent = 90 + i
            });
            db.ServerPerfs.Add(new ServerPerf1min
            {
                CollectTime = start.AddSeconds(i * 3), ServerId = wfe2.Id, CpuPercent = 20 + i
            });
            db.SqlPerfs.Add(new SqlPerf1min
            {
                CollectTime = start.AddSeconds(i * 3), SqlServerId = sql1.Id, CpuPercent = 40 + i
            });
        }
        await db.SaveChangesAsync();

        var result = await LoadTestResourceCorrelator.CorrelateAsync(
            db, start.AddSeconds(1), start.AddSeconds(58));

        Assert.Equal(108m, result.WfeCpuP95);
        Assert.Equal(58m, result.SqlCpuP95);
    }

    [Fact]
    public async Task AddStep_StoresUtcWindowAndResourceP95()
    {
        var start = new DateTime(2026, 10, 17, 12, 0, 0, DateTimeKind.Utc);
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var wfe = new ServerNode { EnvironmentId = 1, ServerName = "WFE1", ServerRole = "WFE" };
        var sql = new ServerNode { EnvironmentId = 1, ServerName = "SQL1", ServerRole = "SQL" };
        db.ServerNodes.AddRange(wfe, sql);
        await db.SaveChangesAsync();
        db.ServerPerfs.Add(new ServerPerf1min
        {
            CollectTime = start.AddSeconds(10), ServerId = wfe.Id, CpuPercent = 42
        });
        db.SqlPerfs.Add(new SqlPerf1min
        {
            CollectTime = start.AddSeconds(10), SqlServerId = sql.Id, CpuPercent = 31
        });
        var run = new LoadTestRun
        {
            Name = "correlation", TargetUrl = "http://example.test/",
            TargetConcurrentUsers = 5000, Status = "Running", CreatedBy = "test"
        };
        db.LoadTestRuns.Add(run);
        await db.SaveChangesAsync();

        var controller = new LoadTestsController(db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Headers["X-User"] = "test";
        controller.Request.Headers["X-Role"] = "SystemAdmin";
        var response = await controller.AddStep(run.Id, new LoadTestStepRequest(
            PercentOfTarget: 1, Concurrency: 10, DurationSeconds: 20,
            RequestCount: 100, ErrorCount: 0, RpsAvg: 5,
            P50Ms: 100, P75Ms: 200, P95Ms: 300, P99Ms: 400,
            StartedUtc: start, FinishedUtc: start.AddSeconds(20), Status: "Pass"));

        Assert.IsType<OkObjectResult>(response);
        var step = await db.LoadTestSteps.SingleAsync(x => x.RunId == run.Id);
        Assert.Equal(start, step.StartedUtc);
        Assert.Equal(start.AddSeconds(20), step.FinishedUtc);
        Assert.Equal(42m, step.WfeCpuP95);
        Assert.Equal(31m, step.SqlCpuP95);
    }

    public void Dispose()
    {
        TestSqlServer.DropDatabase(_dbName);
    }
}
