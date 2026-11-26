using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Archive.Core.Abstractions;
using Monitoring.Api.Controllers;
using Monitoring.Api.Services;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Domain.Availability;
using Xunit;

namespace Monitoring.Api.Tests;

public sealed class CapacityOperationsTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public CapacityOperationsTests()
    {
        _dbName = $"SPM_Test_Ops_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>()
            .UseSqlServer(TestSqlServer.ConnectionString(_dbName))
            .UseSnakeCaseNamingConvention()
            .Options;
    }

    [Fact]
    public void ReportExporter_WritesMarkdownPdfAndXlsxFromSameModel()
    {
        var report = new ReportDocument(
            "容量验证报告", "测试期", "UNKNOWN：样本不足，不能签发承诺。", DateTime.UtcNow,
            new[]
            {
                new ReportSection("结论", "仅用于测试", new[]
                {
                    new ReportTable("指标", new[] { "名称", "值" }, new[] { new[] { "峰值用户", "20,000" } })
                })
            });
        var exporter = new ReportExportService();
        var md = exporter.Export(report, "md", "test");
        var xlsx = exporter.Export(report, "xlsx", "test");
        var pdf = exporter.Export(report, "pdf", "test");

        Assert.Contains("容量验证报告", Encoding.UTF8.GetString(md.Content));
        Assert.Equal("PK", Encoding.ASCII.GetString(xlsx.Content, 0, 2));
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf.Content, 0, 4));
    }

    [Fact]
    public async Task LoadTest_CreateCopyCompareAndExport()
    {
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var controller = LoadController(db);
        var create = await controller.Create(new LoadTestCreateRequest(
            "DMS 5000", "http://dms.example/", 5000,
            ScenarioJson: "{\"pages\":40}", TestedVersion: "v1", SiteUrl: "http://dms.example"));
        Assert.IsType<CreatedAtActionResult>(create);
        var run = await db.LoadTestRuns.SingleAsync();
        Assert.Equal("Draft", run.Status);
        Assert.IsType<OkObjectResult>(await controller.Start(run.Id));

        var start = DateTime.UtcNow.AddMinutes(-5);
        var step = await controller.AddStep(run.Id, new LoadTestStepRequest(
            100, 5000, 60, 3000, 0, 50, 100, 200, 300, 500,
            start, start.AddMinutes(1), Status: "Pass"));
        Assert.IsType<OkObjectResult>(step);
        var finish = await controller.Finish(run.Id, new LoadTestFinishRequest("Completed"));
        Assert.IsType<OkObjectResult>(finish);
        await db.Entry(run).ReloadAsync();
        Assert.Equal("Completed", run.Status);
        Assert.Contains("通过", run.Conclusion);

        Assert.IsType<CreatedAtActionResult>(await controller.Copy(run.Id));
        var copy = await db.LoadTestRuns.OrderByDescending(x => x.Id).FirstAsync();
        Assert.NotEqual(run.Id, copy.Id);
        Assert.Equal("Draft", copy.Status);

        var compare = await controller.Compare(new[] { run.Id, copy.Id });
        Assert.IsType<OkObjectResult>(compare);
        var export = await controller.Export(run.Id, "md");
        var file = Assert.IsType<FileContentResult>(export);
        Assert.Contains("DMS 5000", Encoding.UTF8.GetString(file.FileContents!));
    }

    [Fact]
    public async Task ChangeImpact_AssociatesNearestChangeWithoutClaimingCausality()
    {
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTime.UtcNow;
        db.ServerNodes.Add(new ServerNode { EnvironmentId = 1, ServerName = "WFE1", ServerRole = "WFE" });
        await db.SaveChangesAsync();
        for (var i = 0; i < 12; i++)
        {
            db.CapacityHourlies.Add(new CapacityHourly
            {
                BucketStart = now.AddHours(-12 + i), ServerId = 1,
                PeakActiveUsers5m = i == 10 ? 500 : 100,
                RequestCount = 1000, DynamicRequestCount = 1000,
                PeakRps = i == 10 ? 200 : 20, P95Ms = i == 10 ? 3000 : 500
            });
        }
        db.CapacityChangeEvents.Add(new CapacityChangeEvent
        {
            OccurredUtc = now.AddHours(-1), ChangeType = "Release", Title = "WFE patch",
            Source = "Manual"
        });
        await db.SaveChangesAsync();

        var controller = new CapacityGovernanceController(db);
        var result = await controller.ChangeImpact(24, null, null);
        var ok = Assert.IsType<OkObjectResult>(result);
        var json = System.Text.Json.JsonSerializer.Serialize(ok.Value);
        Assert.Contains("anomalies", json);
        Assert.Contains("WFE patch", json);
        Assert.Contains("association", json);
    }

    [Fact]
    public async Task PlatformHealth_StoresFindingsAndServiceStatuses()
    {
        await using var db = new MonitoringDbContext(_options);
        await db.Database.EnsureCreatedAsync();
        var env = new MonitoringEnvironment { Name = "test", Code = "ops" };
        db.Environments.Add(env);
        await db.SaveChangesAsync();
        db.ServerNodes.Add(new ServerNode
        {
            EnvironmentId = env.Id, ServerName = "SP2019", MachineName = "SP2019",
            ServerRole = "WFE", AgentRole = "ACCESS_COLLECTOR"
        });
        await db.SaveChangesAsync();
        var svc = new PlatformHealthService(db, new SystemClock());
        await svc.ApplyAsync(new Monitoring.Api.Contracts.PlatformHealthRequest(
            "ACCESS", "SP2019", "farm", DateTime.UtcNow,
            HealthAnalyzerCriticalCount: 1, HealthAnalyzerWarningCount: 0,
            HealthAnalyzerSuccessCount: 4, TimerJobFailureCount: 0,
            TimerJobSucceededCount: 1, TimerJobHistoryCount: 1,
            WfeServiceHealthy: true, SearchServiceHealthy: true,
            DistributedCacheHealthy: true, SearchServiceStatus: "Online",
            DistributedCacheStatus: "Online", Reasons: "test",
            HealthFindings: new[] { new Monitoring.Api.Contracts.PlatformHealthFindingRequest(
                "Critical finding", "Critical", "Availability", "CPU saturated", "Scale WFE") },
            ServiceStatuses: new[] { new Monitoring.Api.Contracts.PlatformServiceStatusRequest(
                "Word Viewing Service", "Office Online", "Online", true) }),
            env.Id, "ACCESS");

        Assert.Equal(1, await db.SharePointHealthFindings.CountAsync());
        Assert.Equal(1, await db.SharePointServiceStatuses.CountAsync());
        Assert.Equal("Critical finding", (await db.SharePointHealthFindings.SingleAsync()).Title);
    }

    private static LoadTestsController LoadController(MonitoringDbContext db)
    {
        var controller = new LoadTestsController(db, new ReportExportService())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Headers["X-User"] = "test";
        controller.Request.Headers["X-Role"] = "SystemAdmin";
        return controller;
    }

    public void Dispose() => TestSqlServer.DropDatabase(_dbName);
}
