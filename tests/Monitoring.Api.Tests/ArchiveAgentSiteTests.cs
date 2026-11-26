using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD V1.1 归档 Agent 协议扩展测试（R1/R2/R4/R5/R6/R9）：
/// site 绑定与 claim 路由隔离、ConfigMismatch、worker 级心跳 upsert、Stale 判定、
/// 并发领取无重复（原子性）、吞吐 bytes/s 计算、monitor 聚合。
/// 使用真实 SQL Server 测试库（CustomWebApplicationFactory），同一类内测试用唯一 agentId/job 隔离。
/// </summary>
public class ArchiveAgentSiteTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveAgentSiteTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static HttpRequestMessage Req(HttpMethod m, string url, string? body = null, params (string, string)[] headers)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        foreach (var (k, v) in headers) r.Headers.Add(k, v);
        return r;
    }

    private static async Task<JsonDocument> Json(HttpResponseMessage r)
    {
        r.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync());
    }

    private static readonly (string, string) Agent = ("X-Agent-Token", "demo-agent-token");

    /// <summary>直插一条待归档任务（item + job 成对，带 site_url）。返回 jobId。</summary>
    private async Task<long> SeedJobAsync(string site, string status = "ArchivePending")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var id = $"SITETEST-{Guid.NewGuid():N}";
        db.ArchiveItems.Add(new ArchiveItem
        {
            ArchiveId = id, SiteUrl = site, OriginalUrl = "/Shared Documents/f.txt",
            FileName = "f.txt", FileLength = 1000, Status = status
        });
        db.ArchiveJobs.Add(new ArchiveJob
        {
            JobType = "Archive", ArchiveId = id, Status = status, SiteUrl = site,
            Priority = 1, RequestedAt = DateTime.UtcNow, MaxRetry = 3
        });
        await db.SaveChangesAsync();
        return (await db.ArchiveJobs.SingleAsync(j => j.ArchiveId == id)).Id;
    }

    private static string Hb(string agentId, string site, int leaseSec = 60, string workerJson = "[]")
        => $"{{\"agentId\":\"{agentId}\",\"version\":\"1.1.0\",\"status\":\"Online\",\"siteUrl\":\"{site}\",\"workerLeaseSeconds\":{leaseSec},\"workers\":{workerJson}}}";

    private static string Claim(string agentId, string? site, int leaseSec = 300)
        => $"{{\"agentId\":\"{agentId}\",\"siteUrl\":{(site == null ? "null" : $"\"{site}\"")},\"leaseSeconds\":{leaseSec}}}";

    [Fact]
    public async Task Heartbeat_RegistersSiteUrl_AndWorkers_Upsert()
    {
        var client = _factory.CreateClient();
        var agentId = "T-AGENT-HB";

        // 第一次心跳：site + worker 槽位
        var hb1 = Hb(agentId, "https://site-a.contoso.local", 60,
            "[{\"slot\":1,\"status\":\"Running\",\"processedBytes\":1024,\"successCount\":3,\"failureCount\":1}]");
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", hb1, Agent))).EnsureSuccessStatusCode();

        // 第二次心跳：同槽位更新（upsert 不产生重复行），改 status=Idle
        var hb2 = Hb(agentId, "https://site-a.contoso.local", 60,
            "[{\"slot\":1,\"status\":\"Idle\",\"processedBytes\":2048,\"successCount\":4}]");
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", hb2, Agent))).EnsureSuccessStatusCode();

        using var mon = await Json(await client.GetAsync("/api/archive/agents/monitor"));
        var agent = mon.RootElement.GetProperty("agents").EnumerateArray().First(a => a.GetProperty("agentId").GetString() == agentId);
        Assert.Equal("https://site-a.contoso.local", agent.GetProperty("siteUrl").GetString());
        Assert.Equal("Online", agent.GetProperty("status").GetString());
        var workers = agent.GetProperty("workers").EnumerateArray().ToList();
        Assert.Single(workers);
        Assert.Equal(1, workers[0].GetProperty("slot").GetInt32());
        Assert.Equal("Idle", workers[0].GetProperty("status").GetString());
        Assert.Equal(2048, workers[0].GetProperty("processedBytes").GetInt64());
        Assert.Equal(4, workers[0].GetProperty("successCount").GetInt32());
        Assert.True(workers[0].GetProperty("leaseExpiresAt").GetDateTime() > DateTime.UtcNow);
    }

    [Fact]
    public async Task Heartbeat_DoesNotOverwriteRegisteredSiteUrl_SoClaimStaysBlocked()
    {
        var client = _factory.CreateClient();
        // 登记 site-a
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-CFG", "https://site-a.contoso.local"), Agent))).EnsureSuccessStatusCode();
        // Agent 配错 SiteUrl 后心跳 site-b：登记值必须保留 site-a（防 ConfigMismatch 防护被覆盖绕过）
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-CFG", "https://site-b.contoso.local"), Agent))).EnsureSuccessStatusCode();

        using var mon = await Json(await client.GetAsync("/api/archive/agents/monitor"));
        var agent = mon.RootElement.GetProperty("agents").EnumerateArray().First(a => a.GetProperty("agentId").GetString() == "T-AGENT-CFG");
        Assert.Equal("https://site-a.contoso.local", agent.GetProperty("siteUrl").GetString());

        // claim site-b 仍被拒（ConfigMismatch 防护持续生效）
        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-CFG", "https://site-b.contoso.local"), Agent));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
    }

    [Fact]
    public async Task Monitor_FlagsStale_WhenWorkerLeaseExpired()
    {
        var client = _factory.CreateClient();
        var agentId = "T-AGENT-STALE";
        var hb = Hb(agentId, "https://site-a.contoso.local", 60,
            "[{\"slot\":1,\"status\":\"Running\",\"currentJobId\":42}]");
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", hb, Agent))).EnsureSuccessStatusCode();

        // 手动把租约改成过去（模拟心跳中断）
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var row = await db.ArchiveAgentWorkers.SingleAsync(w => w.AgentId == agentId && w.WorkerSlot == 1);
            row.LeaseExpiresAt = DateTime.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        using var mon = await Json(await client.GetAsync("/api/archive/agents/monitor"));
        var agent = mon.RootElement.GetProperty("agents").EnumerateArray().First(a => a.GetProperty("agentId").GetString() == agentId);
        Assert.Equal("Stale", agent.GetProperty("workers").EnumerateArray().First().GetProperty("status").GetString());
    }

    [Fact]
    public async Task Claim_SiteMismatch_ReturnsConfigMismatch()
    {
        var client = _factory.CreateClient();
        // 心跳登记 site-a，claim 却报 site-b → 409 ConfigMismatch
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-CM", "https://site-a.contoso.local"), Agent))).EnsureSuccessStatusCode();
        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-CM", "https://site-b.contoso.local"), Agent));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("ConfigMismatch", doc.RootElement.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Claim_FiltersBySiteUrl()
    {
        var client = _factory.CreateClient();
        var jobA = await SeedJobAsync("https://site-a.contoso.local");
        var jobB = await SeedJobAsync("https://site-b.contoso.local");

        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-A", "https://site-a.contoso.local"), Agent))).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-B", "https://site-b.contoso.local"), Agent))).EnsureSuccessStatusCode();

        // Agent A 只能领 site-a 的任务
        using var claimA = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-A", "https://site-a.contoso.local"), Agent)));
        Assert.Equal(jobA, claimA.RootElement.GetProperty("jobId").GetInt64());

        // Agent A 再领 → 无其他 site-a 任务 → 204
        var empty = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-A", "https://site-a.contoso.local"), Agent));
        Assert.Equal(HttpStatusCode.NoContent, empty.StatusCode);

        // Agent B 领 site-b 的任务
        using var claimB = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-B", "https://site-b.contoso.local"), Agent)));
        Assert.Equal(jobB, claimB.RootElement.GetProperty("jobId").GetInt64());
    }

    [Fact]
    public async Task ConcurrentClaims_NoDuplicateLease()
    {
        var client = _factory.CreateClient();
        const string site = "https://site-a.contoso.local";
        const int jobCount = 20;
        var jobIds = new List<long>();
        for (var i = 0; i < jobCount; i++) jobIds.Add(await SeedJobAsync(site));

        // 30 个并发 worker 各 claim 一次（真实 SQL Server 行锁 + READPAST 原子领取）
        const int workerCount = 30;
        // claim 的 ConfigMismatch 校验要求：Agent 必须先心跳登记 siteUrl
        foreach (var i in Enumerable.Range(0, workerCount))
            (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb($"T-AGENT-C{i}", site), Agent))).EnsureSuccessStatusCode();

        var tasks = Enumerable.Range(0, workerCount).Select(i =>
            client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim",
                Claim($"T-AGENT-C{i}", site), Agent))).ToArray();
        var responses = await Task.WhenAll(tasks);

        var claimed = new List<long>();
        foreach (var r in responses)
        {
            if (r.StatusCode == HttpStatusCode.NoContent) continue;
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            claimed.Add(doc.RootElement.GetProperty("jobId").GetInt64());
        }

        // 每个任务至多被一个 worker 领取（无重复）；被领取的 jobId 都来自种子集合
        Assert.Equal(claimed.Count, claimed.Distinct().Count());
        Assert.All(claimed, id => Assert.Contains(id, jobIds));

        // 并发令牌验证：每个 job 的 claim_version 应恰好为 1（第二次领取被乐观并发拒绝）
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var versions = await db.ArchiveJobs.Where(j => jobIds.Contains(j.Id)).Select(j => new { j.Id, j.ClaimVersion }).ToListAsync();
            Assert.All(versions, v => Assert.Equal(1, v.ClaimVersion));
        }
    }

    [Fact]
    public async Task Progress_ComputesBytesPerSecond()
    {
        var client = _factory.CreateClient();
        const string site = "https://site-a.contoso.local";
        var jobId = await SeedJobAsync(site);
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-P", site), Agent))).EnsureSuccessStatusCode();

        using var claimDoc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-P", site), Agent)));
        Assert.Equal(jobId, claimDoc.RootElement.GetProperty("jobId").GetInt64());
        var cv = claimDoc.RootElement.GetProperty("claimVersion").GetInt32();

        var progress = (long bytes) => $"{{\"agentId\":\"T-AGENT-P\",\"claimVersion\":{cv},\"bytesProcessed\":{bytes},\"note\":\"x\"}}";
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/progress", progress(1000), Agent))).EnsureSuccessStatusCode();
        await Task.Delay(1100);
        (await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/agent/jobs/{jobId}/progress", progress(2000), Agent))).EnsureSuccessStatusCode();

        using var jobDoc = await Json(await client.GetAsync($"/api/archive/jobs/{jobId}"));
        Assert.Equal(2000, jobDoc.RootElement.GetProperty("bytesProcessed").GetInt64());
        Assert.True(jobDoc.RootElement.GetProperty("bytesPerSecond").GetInt64() > 0, "bytesPerSecond 应大于 0");
    }

    [Fact]
    public async Task Monitor_AggregatesSiteSummary_AndScanState()
    {
        var client = _factory.CreateClient();
        var jobA = await SeedJobAsync("https://site-a.contoso.local");
        // 领走一个使其 Running
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-M", "https://site-a.contoso.local"), Agent))).EnsureSuccessStatusCode();
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-M", "https://site-a.contoso.local"), Agent))).EnsureSuccessStatusCode();

        using var mon = await Json(await client.GetAsync("/api/archive/agents/monitor"));
        var site = mon.RootElement.GetProperty("sites").EnumerateArray().FirstOrDefault(s => s.GetProperty("site").GetString() == "https://site-a.contoso.local");
        Assert.True(!site.Equals(default) && site.GetProperty("total").GetInt32() >= 1 && site.GetProperty("running").GetInt32() >= 1);
        // scans 数组存在（可能为空，空库无策略水位）
        _ = mon.RootElement.GetProperty("scans").EnumerateArray().ToList();
    }

    [Fact]
    public async Task Claim_Reclaims_WhenLeaseExpired()
    {
        // PRD V1.1 A4：Agent 被杀后其 Running 任务在租约过期后可由同网站集其他 Agent 重领
        //（claim SQL WHERE 的 Running + lease 过期分支；claim_version 递增使旧令牌失效）
        var client = _factory.CreateClient();
        var jobId = await SeedJobAsync("https://site-a.contoso.local");

        // Agent A 心跳登记 + 领走（Running + lease_until 未来）
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-RL-A", "https://site-a.contoso.local"), Agent))).EnsureSuccessStatusCode();
        using var okA = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-RL-A", "https://site-a.contoso.local"), Agent)));
        Assert.Equal(jobId, okA.RootElement.GetProperty("jobId").GetInt64());

        // 模拟 Agent A 被杀：租约过期
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var job = await db.ArchiveJobs.SingleAsync(j => j.Id == jobId);
            job.LeaseUntil = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        // Agent B（同 site）心跳 + claim：应重领成功（令牌递增）
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb("T-AGENT-RL-B", "https://site-a.contoso.local"), Agent))).EnsureSuccessStatusCode();
        using var okB = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim("T-AGENT-RL-B", "https://site-a.contoso.local"), Agent)));
        Assert.Equal(jobId, okB.RootElement.GetProperty("jobId").GetInt64());
        Assert.True(okB.RootElement.GetProperty("claimVersion").GetInt32() >= 2, "claim_version 应递增，旧令牌失效");

        using var scope2 = _factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        Assert.Equal("T-AGENT-RL-B", (await db2.ArchiveJobs.SingleAsync(j => j.Id == jobId)).LeaseOwner);
    }

    [Fact]
    public async Task LegacyAgent_HeartbeatAndClaim_WithoutSiteUrl()
    {
        // PRD V1.1 A6：旧版 Agent（无 siteUrl/workers/workerLeaseSeconds 字段）升级期间兼容——
        // 心跳正常登记、claim 走全局池可领任务，不 400/不 ConfigMismatch
        var client = _factory.CreateClient();
        var jobId = await SeedJobAsync("https://site-a.contoso.local");

        // 旧版心跳：仅 agentId/version/status
        var legacyHb = "{\"agentId\":\"T-LEGACY-1\",\"version\":\"1.0.0\",\"status\":\"Online\"}";
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", legacyHb, Agent))).EnsureSuccessStatusCode();

        // 旧版 claim：无 siteUrl → 全局池，应领到任务
        var legacyClaim = "{\"agentId\":\"T-LEGACY-1\"}";
        using var ok = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", legacyClaim, Agent)));
        Assert.Equal(jobId, ok.RootElement.GetProperty("jobId").GetInt64());

        // monitor 显示旧版 Agent：无 site 绑定、无 worker 明细
        using var mon = await Json(await client.GetAsync("/api/archive/agents/monitor"));
        var agent = mon.RootElement.GetProperty("agents").EnumerateArray().First(a => a.GetProperty("agentId").GetString() == "T-LEGACY-1");
        Assert.Equal(JsonValueKind.Null, agent.GetProperty("siteUrl").ValueKind);
        Assert.Empty(agent.GetProperty("workers").EnumerateArray());
    }

    [Fact]
    public async Task ApiScan_PersistsScanState_AfterBatchClear()
    {
        // review 修复回归（PRD V1.1 R7）：ScanPolicyAsync 批次内 ChangeTracker.Clear() 会把 scan_state 分离（detached），
        // 状态/水位必须重新 Attach 才能持久化。空目录扫描（0 命中）也必须落库 Idle + watermark。
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var now = DateTime.UtcNow;
        var policy = new ArchivePolicy
        {
            Name = "api-scan-state-" + Guid.NewGuid().ToString("N"),
            ScopeSiteUrl = "http://sp/sites/api-scan-state",
            LastModifiedDays = 30,
            RequireApproval = false,
            Enabled = true,
            CreatedAt = now, UpdatedAt = now, CreatedBy = "test"
        };
        db.ArchivePolicies.Add(policy);
        await db.SaveChangesAsync();
        var policyId = policy.Id;

        using var client = _factory.CreateClient();
        var resp = await client.PostAsync($"/api/archive/policies/{policyId}/scan", null);
        resp.EnsureSuccessStatusCode();

        using var scope2 = _factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var state = await db2.ArchiveScanStates.SingleAsync(s => s.PolicyId == policyId);
        Assert.Equal("Idle", state.ScanStatus);
        Assert.NotNull(state.WatermarkUtc);
        Assert.NotNull(state.LastScanCompletedUtc);
    }

    // ==================== PRD v3 R6：一机一 Agent + 多网站集绑定 ====================

    private static string HbMulti(string agentId, string machine, string version, string workerJson, params string[] sites)
        => $"{{\"agentId\":\"{agentId}\",\"version\":\"{version}\",\"machineName\":\"{machine}\",\"agentRole\":\"ARCHIVE\",\"status\":\"Online\",\"siteUrls\":[{string.Join(",", sites.Select(s => $"\"{s}\""))}],\"workerLeaseSeconds\":60,\"workers\":{workerJson}}}";

    private static string ClaimSites(string agentId, params string[] sites)
        => $"{{\"agentId\":\"{agentId}\",\"siteUrls\":[{string.Join(",", sites.Select(s => $"\"{s}\""))}],\"leaseSeconds\":300}}";

    private static string Suffix() => Guid.NewGuid().ToString("N").Substring(0, 8);

    /// <summary>清理本用例种下的任务与归档项，避免污染"全局池"用例（旧版无 site 的 claim 会扫到任意 pending 任务）。</summary>
    private async Task CleanupJobsAsync(params long[] jobIds)
    {
        // 数组不能出现在 EF 查询的 Contains 里（.NET 10 → ReadOnlySpan.Contains，EF 抛 TypeLoadException）
        var jobIdList = jobIds.ToList();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var jobs = await db.ArchiveJobs.Where(j => jobIdList.Contains(j.Id)).ToListAsync();
        var archiveIds = jobs.Select(j => j.ArchiveId).Where(x => x != null).Distinct().ToList();
        db.ArchiveJobs.RemoveRange(jobs);
        var items = await db.ArchiveItems.Where(i => archiveIds.Contains(i.ArchiveId)).ToListAsync();
        db.ArchiveItems.RemoveRange(items);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Heartbeat_MultiSite_RegistersSites_AndMonitorShowsMachineAndVersion()
    {
        var client = _factory.CreateClient();
        var sfx = Suffix();
        var agentId = "T-AGENT-MULTI-" + sfx;
        var siteA = $"https://multi-a-{sfx}.contoso.local";
        var siteB = $"https://multi-b-{sfx}.contoso.local";

        var hb = HbMulti(agentId, "APP01", "3.0.0",
            "[{\"slot\":1,\"status\":\"Idle\"},{\"slot\":2,\"status\":\"Idle\"}]", siteA, siteB);
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", hb, Agent))).EnsureSuccessStatusCode();

        using var mon = await Json(await client.GetAsync("/api/archive/agents/monitor"));
        var agent = mon.RootElement.GetProperty("agents").EnumerateArray()
            .First(a => a.GetProperty("agentId").GetString() == agentId);

        Assert.Equal("APP01", agent.GetProperty("machineName").GetString());
        Assert.Equal("3.0.0", agent.GetProperty("version").GetString());
        var sites = agent.GetProperty("sites").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.Equal(2, sites.Count);
        Assert.Contains(siteA, sites);
        Assert.Contains(siteB, sites);

        // worker 行同时登记机器名与版本（按服务器聚合 + 版本漂移检测）
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var workers = await db.ArchiveAgentWorkers.Where(w => w.AgentId == agentId).ToListAsync();
        Assert.Equal(2, workers.Count);
        Assert.All(workers, w => Assert.Equal("APP01", w.MachineName));
        Assert.All(workers, w => Assert.Equal("3.0.0", w.AgentVersion));
    }

    [Fact]
    public async Task Claim_MultiSite_OnlyClaimsRegisteredSites()
    {
        var client = _factory.CreateClient();
        var sfx = Suffix();
        var agentId = "T-AGENT-MSET-" + sfx;
        var siteA = $"https://mset-a-{sfx}.contoso.local";
        var siteB = $"https://mset-b-{sfx}.contoso.local";
        var siteC = $"https://mset-c-{sfx}.contoso.local";

        var hb = HbMulti(agentId, "APP02", "3.0.0", "[]", siteA, siteB);
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", hb, Agent))).EnsureSuccessStatusCode();

        var jobA = await SeedJobAsync(siteA);
        var jobB = await SeedJobAsync(siteB);
        var jobC = await SeedJobAsync(siteC);

        using var c1 = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", ClaimSites(agentId, siteA, siteB), Agent)));
        using var c2 = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", ClaimSites(agentId, siteA, siteB), Agent)));
        var claimedIds = new[] { c1.RootElement.GetProperty("jobId").GetInt64(), c2.RootElement.GetProperty("jobId").GetInt64() };

        Assert.Equal(new[] { jobA, jobB }.OrderBy(x => x).ToArray(), claimedIds.OrderBy(x => x).ToArray());
        Assert.DoesNotContain(jobC, claimedIds);

        // 已登记站点内没有可领任务 → 204（不会越界领取 siteC）
        var c3 = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", ClaimSites(agentId, siteA, siteB), Agent));
        Assert.Equal(HttpStatusCode.NoContent, c3.StatusCode);

        await CleanupJobsAsync(jobA, jobB, jobC);
    }

    [Fact]
    public async Task Claim_RegisteredAgent_UnregisteredSite_ReturnsConfigMismatch()
    {
        var client = _factory.CreateClient();
        var sfx = Suffix();
        var agentId = "T-AGENT-DRIFT-" + sfx;
        var siteA = $"https://drift-a-{sfx}.contoso.local";
        var siteB = $"https://drift-b-{sfx}.contoso.local";
        var siteC = $"https://drift-c-{sfx}.contoso.local";

        var hb = HbMulti(agentId, "APP03", "3.0.0", "[]", siteA, siteB);
        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", hb, Agent))).EnsureSuccessStatusCode();

        // 旧版单值协议声明了未登记的站点 → 409（配置漂移防护在多站点模式下继续生效）
        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim(agentId, siteC), Agent));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
    }

    /// <summary>PRD v3 R7：claim 必须下发存储根目录、后端与加密开关（Agent 据此决定写法，禁止静默降级）。</summary>
    [Fact]
    public async Task Claim_ReturnsStorageRootBackendAndEncryptionFlag()
    {
        var client = _factory.CreateClient();
        var sfx = Suffix();
        var agentId = "T-AGENT-STORE-" + sfx;
        var site = $"https://store-{sfx}.contoso.local";

        (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/heartbeat", Hb(agentId, site), Agent))).EnsureSuccessStatusCode();
        var jobId = await SeedJobAsync(site);

        using var doc = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/jobs/claim", Claim(agentId, site), Agent)));
        Assert.True(doc.RootElement.TryGetProperty("storageRoot", out var root));
        Assert.NotNull(root.GetString());
        Assert.Equal("Local", doc.RootElement.GetProperty("storageBackend").GetString());
        Assert.True(doc.RootElement.TryGetProperty("encryptionEnabled", out var enc));
        Assert.False(enc.GetBoolean());   // 测试环境未配置 Archive:EncryptionKey

        await CleanupJobsAsync(jobId);
    }
}
