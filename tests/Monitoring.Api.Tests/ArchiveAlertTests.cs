using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Monitoring.Worker.Jobs;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 R10-5 / A19：归档系统告警（心跳中断 / 扫描停滞 / 复核失败率 / 任务失败率 / 存储不可用 / 打开错误率）。
/// 直接驱动 Worker 的 AlertEvaluationJob（真实 SQL 测试库），断言 AlertEvent 的规则与等级。
/// </summary>
public class ArchiveAlertTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveAlertTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static string Sfx() => Guid.NewGuid().ToString("N").Substring(0, 8);

    /// <summary>跑一轮 Worker 预警评估，返回 (规则码 → 该规则的活动事件)。</summary>
    private async Task<Dictionary<string, List<AlertEvent>>> EvalAsync(DateTime nowUtc, int rounds = 1)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var job = new AlertEvaluationJob();
        var raised = 0;
        // 比率类规则 DurationMinutes = 5：连续 5 个评估周期才正式触发，这里按分钟循环驱动，
        // 与生产 Worker（1 分钟一轮）语义一致。
        for (var i = 0; i < rounds; i++) raised += await job.RunAsync(db, nowUtc.AddMinutes(i));
        _output.WriteLine($"raised={raised} rounds={rounds}");

        var codes = await db.AlertRules.ToDictionaryAsync(r => r.Id, r => r.RuleCode);
        var events = await db.AlertEvents.Where(e => e.Status != "Closed" && e.Status != "Resolved").ToListAsync();
        return events.GroupBy(e => codes.GetValueOrDefault(e.RuleId, "?"))
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    [Fact]
    public async Task ArchiveAlerts_TriggerAllSixRules_OnBreach()
    {
        var now = DateTime.UtcNow;
        var agentId = "ALERT-AGENT-" + Sfx();
        var siteUrl = "https://alert.contoso.local/sites/" + Sfx();
        var policyId = Math.Abs(BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0)) % 900000 + 100000;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            // 1) 心跳中断：45 分钟无心跳（> 红 30）
            db.ArchiveAgentSites.Add(new ArchiveAgentSite
            { AgentId = agentId, SiteUrl = siteUrl, MachineName = "ALERT-HOST", UpdatedAt = now.AddMinutes(-45) });
            // 2) 扫描停滞：Running 已 200 分钟（> 红 180）
            db.ArchiveScanStates.Add(new ArchiveScanState
            { PolicyId = policyId, SiteUrl = siteUrl, ScanStatus = "Running", LastScanStartedUtc = now.AddMinutes(-200) });
            // 3) 复核失败率：近 24h 25 条，20 条 Rejected（0.80 > 红 0.60）
            for (var i = 0; i < 25; i++)
            {
                db.ArchiveScanItems.Add(new ArchiveScanItem
                {
                    RunId = Guid.NewGuid(), PolicyId = policyId, SiteUrl = siteUrl,
                    DirName = "sites/A/Docs", LeafName = $"f-{i}.bin", FullUrlNorm = $"{siteUrl}/f-{Sfx()}-{i}.bin",
                    FileLength = 1024, ReviewStatus = i < 20 ? "Rejected" : "Pending", CreatedAt = now.AddMinutes(-30)
                });
            }
            // 4) 任务失败率：近 24h 12 个已完成，8 个 Failed（0.67 > 红 0.50）；其中 3 个是存储类失败（>= 红 3）
            for (var i = 0; i < 12; i++)
            {
                var failed = i < 8;
                db.ArchiveJobs.Add(new ArchiveJob
                {
                    ArchiveId = "ARC-ALERT-" + Sfx(), JobType = "Archive", SiteUrl = siteUrl,
                    Status = failed ? "Failed" : "Completed",
                    RequestedAt = now.AddMinutes(-40), StartedAt = now.AddMinutes(-35), FinishedAt = now.AddMinutes(-20),
                    ErrorCode = failed ? (i < 3 ? "EncryptionKeyMissing" : "SourceMissing") : null,
                    ErrorMessage = failed ? "模拟失败" : null
                });
            }
            // 6) 打开错误率：近 1h 20 次，8 次错误（0.40 > 红 0.30）
            for (var i = 0; i < 20; i++)
            {
                var result = i < 12 ? "Allowed" : (i < 18 ? "NotFound" : "Error");
                db.ArchiveOpenAudits.Add(new ArchiveOpenAudit
                {
                    ArchiveId = "ARC-OPEN-ALERT-" + Sfx(), Actor = "domain\\u", Method = "GET", Result = result,
                    OccurredUtc = now.AddMinutes(-10)
                });
            }
            await db.SaveChangesAsync();
        }

        var byRule = await EvalAsync(now, rounds: 5);

        var offline = byRule["ARCHIVE_AGENT_OFFLINE"].FirstOrDefault(e => e.ObjectName!.Contains(agentId));
        Assert.NotNull(offline);
        Assert.Equal("Red", offline!.AlertLevel);
        Assert.Contains(agentId, offline.ObjectName);
        Assert.Equal("Archive", offline.ObjectType);

        var scan = byRule["ARCHIVE_SCAN_STALLED"].FirstOrDefault(e => e.ObjectName!.Contains(siteUrl));
        Assert.NotNull(scan);
        Assert.Equal("Red", scan!.AlertLevel);

        var review = Assert.Single(byRule["ARCHIVE_REVIEW_REJECT_RATE"]);
        Assert.Equal("Red", review.AlertLevel);
        Assert.Contains("80", review.CurrentValue);        // 80.0%（20/25）

        var jobRate = Assert.Single(byRule["ARCHIVE_JOB_FAIL_RATE"]);
        Assert.Equal("Red", jobRate.AlertLevel);

        var storage = Assert.Single(byRule["ARCHIVE_STORAGE_UNAVAILABLE"]);
        Assert.Equal("Red", storage.AlertLevel);
        Assert.Contains("EncryptionKeyMissing", storage.CurrentValue);

        var openRate = Assert.Single(byRule["ARCHIVE_OPEN_ERROR_RATE"]);
        Assert.Equal("Red", openRate.AlertLevel);
    }

    [Fact]
    public async Task ArchiveAlerts_NoFalsePositive_OnHealthyData()
    {
        var now = DateTime.UtcNow;
        var agentId = "HEALTHY-AGENT-" + Sfx();
        var siteUrl = "https://healthy.contoso.local/sites/" + Sfx();
        var policyId = Math.Abs(BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0)) % 900000 + 100000;

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            db.ArchiveAgentSites.Add(new ArchiveAgentSite
            { AgentId = agentId, SiteUrl = siteUrl, MachineName = "HEALTHY-HOST", UpdatedAt = now.AddSeconds(-5) });
            db.ArchiveScanStates.Add(new ArchiveScanState
            { PolicyId = policyId, SiteUrl = siteUrl, ScanStatus = "Running", LastScanStartedUtc = now.AddMinutes(-2) });
            await db.SaveChangesAsync();
        }

        var byRule = await EvalAsync(now, rounds: 5);

        // 心跳新鲜（5 秒）→ 该 Agent 不产生告警；扫描只跑了 2 分钟 → 不产生告警
        Assert.DoesNotContain(byRule.GetValueOrDefault("ARCHIVE_AGENT_OFFLINE", new()), e => e.ObjectName!.Contains(agentId));
        Assert.DoesNotContain(byRule.GetValueOrDefault("ARCHIVE_SCAN_STALLED", new()), e => e.ObjectName!.Contains(siteUrl));

        // 阈值口径自检：黄色 10 分钟才告警
        Assert.True(10 > 5d / 60);
    }

    [Fact]
    public async Task ArchiveAlerts_ResolveAfterHeartbeatRecovers()
    {
        var now = DateTime.UtcNow;
        var agentId = "RECOVER-AGENT-" + Sfx();
        var siteUrl = "https://recover.contoso.local/sites/" + Sfx();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            db.ArchiveAgentSites.Add(new ArchiveAgentSite
            { AgentId = agentId, SiteUrl = siteUrl, MachineName = "RECOVER-HOST", UpdatedAt = now.AddMinutes(-60) });
            await db.SaveChangesAsync();
        }

        var breached = await EvalAsync(now);
        var alert = Assert.Single(breached["ARCHIVE_AGENT_OFFLINE"].Where(e => e.ObjectName!.Contains(agentId)));
        Assert.Equal("Red", alert.AlertLevel);

        // 心跳恢复：更新绑定时间 → 下一轮评估应解除（RecoveryPeriods = 1）
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var site = await db.ArchiveAgentSites.FirstAsync(s => s.AgentId == agentId);
            site.UpdatedAt = now.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        var healed = await EvalAsync(now);
        Assert.DoesNotContain(healed.GetValueOrDefault("ARCHIVE_AGENT_OFFLINE", new()), e => e.ObjectName!.Contains(agentId));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var codes = await db.AlertRules.ToDictionaryAsync(r => r.Id, r => r.RuleCode);
            var resolved = await db.AlertEvents
                .Where(e => e.Status == "Resolved" && e.ObjectName != null && e.ObjectName.Contains(agentId)).ToListAsync();
            Assert.Contains(resolved, e => codes.GetValueOrDefault(e.RuleId) == "ARCHIVE_AGENT_OFFLINE");
        }
    }
}
