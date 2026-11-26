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
/// PRD v3 R4/R5：FastScan 策略下发、候选上报（幂等）与 SOM 复核闸门。
/// 复核闸门是"数据库发现"与"删源"之间的唯一通路——只有 Verified 才允许建 archive_item/archive_job。
/// 每个用例自带策略与清理，避免污染全局池（旧版无 site 的 claim 会扫到任意 pending 任务）。
/// </summary>
public class ArchiveFastScanTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveFastScanTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static readonly (string, string) Agent = ("X-Agent-Token", "demo-agent-token");

    private static HttpRequestMessage Req(HttpMethod m, string url, string? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        r.Headers.Add(Agent.Item1, Agent.Item2);
        return r;
    }

    private static async Task<JsonDocument> Json(HttpResponseMessage r)
    {
        r.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync());
    }

    private async Task<(long PolicyId, string Site)> SeedPolicyAsync(bool requireApproval, bool enabled = true)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var sfx = Guid.NewGuid().ToString("N").Substring(0, 8);
        var site = $"https://fastscan-{sfx}.contoso.local";
        var now = DateTime.UtcNow;
        var p = new ArchivePolicy
        {
            Name = "fastscan-" + sfx, ScopeSiteUrl = site, FolderPath = "/",
            LastModifiedDays = 180, RequireApproval = requireApproval, Enabled = enabled,
            CreatedAt = now, UpdatedAt = now, CreatedBy = "test"
        };
        db.ArchivePolicies.Add(p);
        await db.SaveChangesAsync();
        return (p.Id, site);
    }

    /// <summary>清理本用例产生的全部数据（策略、候选、归档项、任务、扫描状态），保证不污染其他用例。</summary>
    private async Task CleanupAsync(params long[] policyIds)
    {
        // 数组不能出现在 EF 查询的 Contains 里（.NET 10 → ReadOnlySpan.Contains，EF 抛 TypeLoadException）
        var pidList = policyIds.ToList();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var items = await db.ArchiveItems.Where(i => i.PolicyId != null && pidList.Contains(i.PolicyId.Value)).ToListAsync();
        var archiveIds = items.Select(i => i.ArchiveId).ToList();
        var jobs = await db.ArchiveJobs.Where(j => j.ArchiveId != null && archiveIds.Contains(j.ArchiveId)).ToListAsync();
        var events = await db.ArchiveEvents.Where(e => e.ArchiveId != null && archiveIds.Contains(e.ArchiveId)).ToListAsync();
        db.ArchiveJobs.RemoveRange(jobs);
        db.ArchiveEvents.RemoveRange(events);
        db.ArchiveItems.RemoveRange(items);
        db.ArchiveScanItems.RemoveRange(await db.ArchiveScanItems.Where(s => pidList.Contains(s.PolicyId)).ToListAsync());
        db.ArchiveScanStates.RemoveRange(await db.ArchiveScanStates.Where(s => pidList.Contains(s.PolicyId)).ToListAsync());
        db.ArchivePolicies.RemoveRange(await db.ArchivePolicies.Where(p => pidList.Contains(p.Id)).ToListAsync());
        await db.SaveChangesAsync();
    }

    private static string UploadBody(string agentId, Guid runId, string site, long policyId, params object[] items)
        => JsonSerializer.Serialize(new
        {
            agentId, runId, siteUrl = site, policyId,
            watermarkDirName = "sites/A/Shared Documents", watermarkLeafName = "a.zip",
            items
        });

    private static object File(string dir, string leaf, long length = 60L * 1024 * 1024)
        => new
        {
            dirName = dir, leafName = leaf, type = 0, length,
            modifiedUtc = DateTime.UtcNow.AddDays(-400), createdUtc = DateTime.UtcNow.AddDays(-800)
        };

    [Fact]
    public async Task AgentPolicies_ReturnsOnlyEnabledPoliciesForSite()
    {
        var client = _factory.CreateClient();
        var (enabledId, site) = await SeedPolicyAsync(requireApproval: false);
        var (disabledId, _) = await SeedPolicyAsync(requireApproval: false, enabled: false);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var disabled = await db.ArchivePolicies.SingleAsync(p => p.Id == disabledId);
            disabled.ScopeSiteUrl = site;   // 同一站点但禁用 → 不应下发
            await db.SaveChangesAsync();
        }

        using var doc = await Json(await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/agent/policies?siteUrl={Uri.EscapeDataString(site)}")));
        var policies = doc.RootElement.GetProperty("policies").EnumerateArray().ToList();

        var only = Assert.Single(policies);
        Assert.Equal(enabledId, only.GetProperty("policyId").GetInt64());
        Assert.True(only.GetProperty("excludeSystemPaths").GetBoolean());   // 系统路径硬排除随策略下发
        Assert.True(only.GetProperty("excludeProtected").GetBoolean());

        await CleanupAsync(enabledId, disabledId);
    }

    [Fact]
    public async Task FastScan_Upload_IsIdempotent_And_RejectsFolders()
    {
        var client = _factory.CreateClient();
        var (policyId, site) = await SeedPolicyAsync(requireApproval: false);
        var runId = Guid.NewGuid();
        var body = UploadBody("T-FS-1", runId, site, policyId,
            File("sites/A/Shared Documents", "a.zip"),
            new { dirName = "sites/A/Shared Documents", leafName = "folder", type = 1, length = 0L, modifiedUtc = DateTime.UtcNow.AddDays(-400), createdUtc = DateTime.UtcNow.AddDays(-800) },
            File("sites/A/Shared Documents", "a.zip"));   // 同批次重复

        using var first = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/fast", body)));
        Assert.Equal(1, first.RootElement.GetProperty("accepted").GetInt32());
        Assert.Equal(1, first.RootElement.GetProperty("duplicates").GetInt32());
        Assert.Equal(1, first.RootElement.GetProperty("rejected").GetInt32());

        using var second = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/fast", body)));
        Assert.Equal(0, second.RootElement.GetProperty("accepted").GetInt32());   // 重跑同 runId 不重复入库

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var rows = await db.ArchiveScanItems.Where(s => s.PolicyId == policyId).ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal("Pending", row.ReviewStatus);
        Assert.Equal(".zip", Path.GetExtension(row.LeafName));
        Assert.Equal(60L * 1024 * 1024, row.FileLength);

        using var mon = await Json(await client.GetAsync("/api/archive/agents/monitor"));
        var scanItems = mon.RootElement.GetProperty("scanItems").EnumerateArray().ToList();
        Assert.Contains(scanItems, x => x.GetProperty("status").GetString() == "Pending" && x.GetProperty("count").GetInt32() >= 1);

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task ScanReview_Verified_QueuesJob_ForStreamingPolicy()
    {
        var client = _factory.CreateClient();
        var (policyId, site) = await SeedPolicyAsync(requireApproval: false);
        var runId = Guid.NewGuid();
        using (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/fast",
            UploadBody("T-FS-2", runId, site, policyId, File("sites/A/Shared Documents", "keep.zip")))))) { }

        var url = "/sites/A/Shared Documents/keep.zip";
        var review = JsonSerializer.Serialize(new { agentId = "T-FS-2", runId, decisions = new[] { new { url, status = "Verified", error = (string?)null } } });
        using var res = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/review", review)));
        Assert.Equal(1, res.RootElement.GetProperty("verified").GetInt32());
        Assert.Equal(1, res.RootElement.GetProperty("queued").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var scanRow = await db.ArchiveScanItems.SingleAsync(s => s.RunId == runId);
        Assert.Equal("Queued", scanRow.ReviewStatus);
        var item = await db.ArchiveItems.SingleAsync(i => i.PolicyId == policyId && i.OriginalUrl == url);
        Assert.Equal("ArchivePending", item.Status);
        var job = await db.ArchiveJobs.SingleAsync(j => j.ArchiveId == item.ArchiveId);
        Assert.Equal("ArchivePending", job.Status);
        Assert.Equal(site, job.SiteUrl);

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task ScanReview_Rejected_DoesNotQueue()
    {
        var client = _factory.CreateClient();
        var (policyId, site) = await SeedPolicyAsync(requireApproval: false);
        var runId = Guid.NewGuid();
        using (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/fast",
            UploadBody("T-FS-3", runId, site, policyId, File("sites/A/Shared Documents", "locked.zip")))))) { }

        var review = JsonSerializer.Serialize(new
        {
            agentId = "T-FS-3", runId,
            decisions = new[] { new { url = "/sites/A/Shared Documents/locked.zip", status = "Rejected", error = "签出" } }
        });
        using var res = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/review", review)));
        Assert.Equal(0, res.RootElement.GetProperty("queued").GetInt32());
        Assert.Equal(1, res.RootElement.GetProperty("rejected").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var row = await db.ArchiveScanItems.SingleAsync(s => s.RunId == runId);
        Assert.Equal("Rejected", row.ReviewStatus);
        Assert.Equal("签出", row.ReviewError);
        Assert.False(await db.ArchiveItems.AnyAsync(i => i.PolicyId == policyId));

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task ScanReview_RequireApproval_CreatesCandidateWithoutJob()
    {
        var client = _factory.CreateClient();
        var (policyId, site) = await SeedPolicyAsync(requireApproval: true);
        var runId = Guid.NewGuid();
        using (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/fast",
            UploadBody("T-FS-4", runId, site, policyId, File("sites/A/Shared Documents", "review.zip")))))) { }

        var review = JsonSerializer.Serialize(new { agentId = "T-FS-4", runId, decisions = new[] { new { url = "/sites/A/Shared Documents/review.zip", status = "Verified", error = (string?)null } } });
        using (await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/review", review)))) { }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var item = await db.ArchiveItems.SingleAsync(i => i.PolicyId == policyId);
        Assert.Equal("Candidate", item.Status);                                  // 需审批 → 只建候选
        Assert.False(await db.ArchiveJobs.AnyAsync(j => j.ArchiveId == item.ArchiveId));

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task FastScan_Upload_SiteMismatch_Returns409()
    {
        var client = _factory.CreateClient();
        var (policyId, _) = await SeedPolicyAsync(requireApproval: false);
        var body = UploadBody("T-FS-5", Guid.NewGuid(), "https://other-site.contoso.local", policyId,
            File("sites/A/Shared Documents", "x.zip"));

        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/fast", body));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);

        await CleanupAsync(policyId);
    }
}
