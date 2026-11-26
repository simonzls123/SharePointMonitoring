using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Controllers;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Tests;

public sealed class ProcessOnlyInstallationTests
{
    [Theory]
    [InlineData(false, true, 0, "PASS")]
    [InlineData(false, true, 60, "FAIL")]
    [InlineData(true, true, 0, "FAIL")]
    [InlineData(false, false, 0, "FAIL")]
    public async Task InstallationUsesTheEnabledDataPlane(bool performance, bool processes, int snapshotAgeSeconds, string expected)
    {
        var database = "SPM_Test_ProcessOnly_" + Guid.NewGuid().ToString("N");
        var cs = TestSqlServer.CreateDatabase(database);
        try
        {
            await using var db = new MonitoringDbContext(new DbContextOptionsBuilder<MonitoringDbContext>()
                .UseSqlServer(cs).UseSnakeCaseNamingConvention().Options);
            await db.Database.EnsureCreatedAsync();
            var now = DateTime.UtcNow;
            var node = new ServerNode { ServerName = "test-app", AgentId = "test-process-agent", ServerRole = "APP", LastHeartbeat = now };
            db.ServerNodes.Add(node);
            await db.SaveChangesAsync();
            db.AgentModuleRuntimeStatuses.AddRange(
                new AgentModuleRuntimeStatus { ServerNodeId = node.Id, ModuleKey = "Performance", EffectiveEnabled = performance, RuntimeState = performance ? "Running" : "Disabled", LastSuccessUtc = performance ? now : null },
                new AgentModuleRuntimeStatus { ServerNodeId = node.Id, ModuleKey = "ProcessMonitoring", EffectiveEnabled = processes, RuntimeState = processes ? "Running" : "Disabled", LastSuccessUtc = processes ? now : null });
            db.ProcessActivityLatest.Add(new ProcessActivityLatest { ServerId = node.Id, ObservedUtc = now.AddSeconds(-snapshotAgeSeconds), ReceivedUtc = now, InstanceId = "test", Sequence = 1 });
            await db.SaveChangesAsync();
            // No server_perf or generic ingest batch: the process loop writes through its own SQL protocol.
            var response = Assert.IsType<OkObjectResult>(await new HealthController(db).Installation("test-process-agent", "WfeAgent", now.AddMinutes(-2), default));
            var json = JsonSerializer.SerializeToElement(response.Value);
            Assert.Equal(expected, json.GetProperty("status").GetString());
            if (!performance && processes)
            {
                var checks = json.GetProperty("checks").EnumerateArray().ToArray();
                Assert.Contains(checks, x => x.GetProperty("name").GetString() == "process_activity_latest");
                Assert.DoesNotContain(checks, x => x.GetProperty("name").GetString() == "server_perf_1min");
            }
        }
        finally { TestSqlServer.DropDatabase(database); }
    }

    [Theory]
    [InlineData(0, "PASS")]
    [InlineData(60, "FAIL")]
    public async Task PerformanceWfeAcceptanceAlsoRequiresFreshProcessSnapshot(int snapshotAgeSeconds, string expected)
    {
        var database = "SPM_Test_WfeInstallation_" + Guid.NewGuid().ToString("N");
        var cs = TestSqlServer.CreateDatabase(database);
        try
        {
            await using var db = new MonitoringDbContext(new DbContextOptionsBuilder<MonitoringDbContext>()
                .UseSqlServer(cs).UseSnakeCaseNamingConvention().Options);
            await db.Database.EnsureCreatedAsync();
            var now = DateTime.UtcNow;
            var node = new ServerNode
            {
                ServerName = "test-wfe",
                AgentId = "test-wfe-agent",
                ServerRole = "WFE",
                LastHeartbeat = now
            };
            db.ServerNodes.Add(node);
            await db.SaveChangesAsync();
            db.AgentModuleRuntimeStatuses.AddRange(
                new AgentModuleRuntimeStatus
                {
                    ServerNodeId = node.Id,
                    ModuleKey = "Performance",
                    EffectiveEnabled = true,
                    RuntimeState = "Running",
                    LastSuccessUtc = now
                },
                new AgentModuleRuntimeStatus
                {
                    ServerNodeId = node.Id,
                    ModuleKey = "ProcessMonitoring",
                    EffectiveEnabled = true,
                    RuntimeState = "Starting",
                    LastSuccessUtc = now
                });
            db.ServerPerfs.Add(new ServerPerf1min
            {
                CollectTime = now,
                ServerId = node.Id,
                CpuPercent = 10,
                ProcessorQueueLength = 0,
                MemoryAvailableMb = 1024,
                MemoryAvailablePercent = 50,
                DiskFreePercentMin = 40
            });
            db.IngestBatches.Add(new IngestBatch
            {
                BatchId = Guid.NewGuid().ToString("N"),
                AgentId = node.AgentId,
                ReceivedAt = now,
                RecordCount = 1
            });
            db.ProcessActivityLatest.Add(new ProcessActivityLatest
            {
                ServerId = node.Id,
                ObservedUtc = now.AddSeconds(-snapshotAgeSeconds),
                ReceivedUtc = now,
                InstanceId = "test",
                Sequence = 1
            });
            await db.SaveChangesAsync();

            var response = Assert.IsType<OkObjectResult>(
                await new HealthController(db).Installation("test-wfe-agent", "WfeAgent", now.AddMinutes(-2), default));
            var json = JsonSerializer.SerializeToElement(response.Value);
            Assert.Equal(expected, json.GetProperty("status").GetString());
            Assert.Contains(json.GetProperty("checks").EnumerateArray(),
                x => x.GetProperty("name").GetString() == "process_activity_delivery");
        }
        finally { TestSqlServer.DropDatabase(database); }
    }
}
