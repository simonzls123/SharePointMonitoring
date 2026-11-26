using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Worker.Jobs;
using Xunit;

namespace Monitoring.Api.Tests;

public sealed class CapacityAlertRulesTests : IDisposable
{
    private readonly string _dbName;
    private readonly DbContextOptions<MonitoringDbContext> _options;

    public CapacityAlertRulesTests()
    {
        _dbName = $"SPM_Test_AlertCapacity_{Guid.NewGuid():N}";
        TestSqlServer.CreateDatabase(_dbName);
        _options = new DbContextOptionsBuilder<MonitoringDbContext>()
            .UseSqlServer(TestSqlServer.ConnectionString(_dbName))
            .UseSnakeCaseNamingConvention()
            .Options;
    }

    [Fact]
    public async Task SqlCpuRule_RaisesAndResolvesForSqlObjectIdentity()
    {
        var now = new DateTime(2026, 10, 18, 12, 0, 0, DateTimeKind.Utc);
        long nodeId;
        await using (var seed = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(seed);
            await DbSeeder.SeedBaselineAsync(seed);
            var env = await seed.Environments.FirstAsync();
            var node = new ServerNode
            {
                EnvironmentId = env.Id, ServerName = "SQL-TEST", ServerRole = "SQL",
                AgentId = "SQL-TEST"
            };
            seed.ServerNodes.Add(node);
            await seed.SaveChangesAsync();
            nodeId = node.Id;
            seed.SqlPerfs.Add(new SqlPerf1min
            {
                CollectTime = now.AddSeconds(-30), SqlServerId = nodeId,
                CpuPercent = 95, HostCpuPercent = 97
            });
            await seed.SaveChangesAsync();
        }

        for (var i = 0; i < 6; i++)
        {
            await using var db = new MonitoringDbContext(_options);
            await new AlertEvaluationJob().RunAsync(db, now);
        }

        long ruleId;
        await using (var check = new MonitoringDbContext(_options))
        {
            var rule = await check.AlertRules.SingleAsync(x => x.RuleCode == "SQL_CPU_HIGH");
            ruleId = rule.Id;
            var evt = await check.AlertEvents.SingleAsync(x => x.RuleId == ruleId && x.ObjectId == nodeId);
            Assert.Equal("SQL", evt.ObjectType);
            Assert.Equal("Open", evt.Status);
        }

        await using (var clear = new MonitoringDbContext(_options))
        {
            var samples = await clear.SqlPerfs.Where(x => x.SqlServerId == nodeId).ToListAsync();
            foreach (var sample in samples) sample.CpuPercent = 5;
            await clear.SaveChangesAsync();
        }
        for (var i = 0; i < 5; i++)
        {
            await using var db = new MonitoringDbContext(_options);
            await new AlertEvaluationJob().RunAsync(db, now.AddMinutes(i + 1));
        }
        await using var final = new MonitoringDbContext(_options);
        var finalEvent = await final.AlertEvents.SingleAsync(x => x.RuleId == ruleId && x.ObjectId == nodeId);
        Assert.Equal("Resolved", finalEvent.Status);
    }

    [Fact]
    public async Task RequestsRejectedRule_RaisesFromWfeDelta()
    {
        var now = new DateTime(2026, 10, 18, 12, 0, 0, DateTimeKind.Utc);
        long nodeId;
        await using (var seed = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(seed);
            await DbSeeder.SeedBaselineAsync(seed);
            var env = await seed.Environments.FirstAsync();
            var node = new ServerNode
            {
                EnvironmentId = env.Id, ServerName = "WFE-TEST", ServerRole = "WFE",
                AgentId = "WFE-TEST"
            };
            seed.ServerNodes.Add(node);
            await seed.SaveChangesAsync();
            nodeId = node.Id;
            seed.ServerPerfs.Add(new ServerPerf1min
            {
                CollectTime = now.AddSeconds(-30), ServerId = nodeId, CpuPercent = 20,
                ProcessorQueueLength = 0, MemoryAvailableMb = 4096, MemoryAvailablePercent = 60,
                DiskFreePercentMin = 50, IisCurrentConnections = 10, AspnetRequestsQueued = 0,
                AspnetRequestWaitTimeMs = 10
            });
            seed.ServerPerfDetails.Add(new ServerPerfDetail1min
            {
                CollectTime = now.AddSeconds(-30), ServerId = nodeId,
                AspnetRequestsRejectedDelta = 5
            });
            await seed.SaveChangesAsync();
        }
        await using (var db = new MonitoringDbContext(_options))
        {
            await new AlertEvaluationJob().RunAsync(db, now);
        }
        await using var check = new MonitoringDbContext(_options);
        var rule = await check.AlertRules.SingleAsync(x => x.RuleCode == "REQUESTS_REJECTED");
        Assert.Contains(await check.AlertEvents.ToListAsync(),
            x => x.RuleId == rule.Id && x.ObjectId == nodeId && x.ObjectType == "Server");
    }

    [Fact]
    public async Task ProcessCpuRule_RaisesForCapturedPrimaryProcess()
    {
        var now = new DateTime(2026, 10, 18, 12, 0, 0, DateTimeKind.Utc);
        long nodeId;
        await using (var seed = new MonitoringDbContext(_options))
        {
            await DbSeeder.EnsureCreatedAsync(seed);
            await DbSeeder.SeedBaselineAsync(seed);
            var env = await seed.Environments.FirstAsync();
            var node = new ServerNode
            {
                EnvironmentId = env.Id, ServerName = "WFE-PROC", ServerRole = "WFE", AgentId = "WFE-PROC"
            };
            seed.ServerNodes.Add(node);
            await seed.SaveChangesAsync();
            nodeId = node.Id;
            seed.ProcessForensicsSnapshots.Add(new ProcessForensicsSnapshot
            {
                CollectTime = now.AddSeconds(-30), ServerId = nodeId, HostCpuPercent = 99,
                TriggerReason = "process_cpu=99%;top=bad.exe(77)",
                ProcessCount = 1, ProcessesJson = "[]",
                PrimaryProcessId = 77, PrimaryProcessName = "bad.exe",
                PrimaryCpuPercent = 99, PrimaryThreadCount = 32
            });
            await seed.SaveChangesAsync();
        }
        await using (var db = new MonitoringDbContext(_options))
        {
            await new AlertEvaluationJob().RunAsync(db, now);
        }
        await using var check = new MonitoringDbContext(_options);
        var rule = await check.AlertRules.SingleAsync(x => x.RuleCode == "PROCESS_CPU_HIGH");
        var evt = await check.AlertEvents.SingleAsync(x => x.RuleId == rule.Id && x.ObjectId == nodeId);
        Assert.Equal("Server", evt.ObjectType);
        Assert.Equal("Open", evt.Status);
    }

    public void Dispose() => TestSqlServer.DropDatabase(_dbName);
}
