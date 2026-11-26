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
/// PRD v3 R8 降级链：只读代理不可用时的"按需水合"（先还原再打开），必须幂等且需要身份。
/// </summary>
public class ArchiveRecallTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveRecallTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static HttpRequestMessage Req(HttpMethod m, string url, string? body = null, string? user = "domain\\u1")
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (user != null) r.Headers.Add("X-User", user);
        return r;
    }

    /// <summary>Agent 协议请求：需 X-Agent-Token（与 ArchiveAgentSiteTests 一致）。</summary>
    private static HttpRequestMessage AgentReq(HttpMethod m, string url, string? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        r.Headers.Add("X-Agent-Token", "demo-agent-token");
        r.Headers.Add("X-User", "WIN-APP02");
        return r;
    }

    private async Task<string> SeedAsync(string status)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var id = "ARC-RECALL-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        db.ArchiveItems.Add(new ArchiveItem
        {
            ArchiveId = id, SiteUrl = "https://recall.contoso.local/sites/A",
            OriginalUrl = "/sites/A/Shared Documents/" + id + ".bin", FileName = id + ".bin",
            FileLength = 100, Sha256 = "sha-" + id, Status = status, ArchivedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task CleanupAsync(params string[] ids)
    {
        // 数组不能出现在 EF 查询的 Contains 里（.NET 10 → ReadOnlySpan.Contains，EF 抛 TypeLoadException）
        var idList = ids.ToList();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        db.ArchiveJobs.RemoveRange(await db.ArchiveJobs.Where(j => j.ArchiveId != null && idList.Contains(j.ArchiveId)).ToListAsync());
        db.ArchiveEvents.RemoveRange(await db.ArchiveEvents.Where(e => e.ArchiveId != null && idList.Contains(e.ArchiveId)).ToListAsync());
        db.ArchiveItems.RemoveRange(await db.ArchiveItems.Where(i => idList.Contains(i.ArchiveId)).ToListAsync());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Recall_ArchivedItem_CreatesRestoreJob()
    {
        var id = await SeedAsync("Archived");
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveId = id, conflictMode = "Rename" });

        using var doc = JsonDocument.Parse(await (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/online-open/recall", body))).Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("recalled").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("alreadyRequested").GetBoolean());
        var jobId = doc.RootElement.GetProperty("jobId").GetInt64();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var job = await db.ArchiveJobs.SingleAsync(j => j.Id == jobId);
        Assert.Equal("Restore", job.JobType);
        Assert.Equal("RestoreRequested", job.Status);
        // 现场事故：水合必须把冲突模式带给 Agent（否则 Agent 默认 Rename，内容被写成 xxx.restored-*.bin，原位置仍是占位）
        Assert.Equal("Rename", job.TargetOverridePath);
        Assert.Equal("domain\\u1", job.RequestedBy);   // 还原请求人下发（Agent 侧用它复核用户对原库权限）
        Assert.Equal("RestoreRequested", (await db.ArchiveItems.SingleAsync(i => i.ArchiveId == id)).Status);
        Assert.True(await db.ArchiveEvents.AnyAsync(e => e.ArchiveId == id && e.EventType == "RecallRequested"));

        await CleanupAsync(id);
    }

    [Fact]
    public async Task Recall_WithoutConflictMode_DefaultsToOverwrite_InPlace()
    {
        var id = await SeedAsync("Archived");
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveId = id });

        using var doc = JsonDocument.Parse(await (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/online-open/recall", body))).Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("recalled").GetBoolean());
        var jobId = doc.RootElement.GetProperty("jobId").GetInt64();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var job = await db.ArchiveJobs.SingleAsync(j => j.Id == jobId);
        // 水合目标就是"回到原位置"：未显式指定时按 Overwrite（否则原地占位仍在，用户以为没还原）
        Assert.Equal("Overwrite", job.TargetOverridePath);

        await CleanupAsync(id);
    }

    /// <summary>
    /// 现场缺陷（2026-09-19 真机 E2E）：走"还原接口"建的 Restore 任务没写 site_url，
    /// 而 Agent 是按 SiteUrls 领取（claim 按 site_url 过滤）→ 任务永远停在 RestoreRequested（claim_version=0）。
    /// </summary>
    [Fact]
    public async Task RestoreJob_CarriesSiteUrl_SoSiteBoundAgentsCanClaimIt()
    {
        var id = await SeedAsync("Archived");
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { conflictMode = "Overwrite" });

        var resp = await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/items/{id}/restore", body));
        Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
        var jobId = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.GetProperty("jobId").GetInt64();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var job = await db.ArchiveJobs.SingleAsync(j => j.Id == jobId);
        var item = await db.ArchiveItems.SingleAsync(i => i.ArchiveId == id);
        Assert.Equal("Restore", job.JobType);
        Assert.Equal(item.SiteUrl, job.SiteUrl);            // ← 关键：必须带站点，否则按站点领取的 Agent 领不到
        Assert.False(string.IsNullOrWhiteSpace(job.SiteUrl));

        // 该站点绑定的 Agent 应能领到（用站点集合领取）
        var claimed = await client.SendAsync(AgentReq(HttpMethod.Post, "/api/archive/agent/jobs/claim",
            JsonSerializer.Serialize(new { agentId = "AGENT-UNIT-" + Guid.NewGuid().ToString("N").Substring(0, 6), siteUrls = new[] { item.SiteUrl } })));
        Assert.Equal(System.Net.HttpStatusCode.OK, claimed.StatusCode);
        var jobJson = JsonDocument.Parse(await claimed.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(jobId, jobJson.GetProperty("jobId").GetInt64());

        await CleanupAsync(id);
    }

    [Fact]
    public async Task Recall_IsIdempotent_WhenAlreadyRequested()
    {
        var id = await SeedAsync("Archived");
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveId = id });

        using var first = JsonDocument.Parse(await (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/online-open/recall", body))).Content.ReadAsStringAsync());
        var firstJob = first.RootElement.GetProperty("jobId").GetInt64();
        using var second = JsonDocument.Parse(await (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/online-open/recall", body))).Content.ReadAsStringAsync());

        Assert.True(second.RootElement.GetProperty("recalled").GetBoolean());
        Assert.True(second.RootElement.GetProperty("alreadyRequested").GetBoolean());
        Assert.Equal(firstJob, second.RootElement.GetProperty("jobId").GetInt64());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        Assert.Equal(1, await db.ArchiveJobs.CountAsync(j => j.ArchiveId == id));   // 不重复建任务

        await CleanupAsync(id);
    }

    [Fact]
    public async Task Recall_NonArchivedItem_IsNotRecalled()
    {
        var id = await SeedAsync("Candidate");
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveId = id });

        using var doc = JsonDocument.Parse(await (await client.SendAsync(Req(HttpMethod.Post, "/api/archive/online-open/recall", body))).Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("recalled").GetBoolean());
        Assert.Equal("Candidate", doc.RootElement.GetProperty("status").GetString());

        await CleanupAsync(id);
    }

    [Fact]
    public async Task Recall_Anonymous_IsDenied()
    {
        var id = await SeedAsync("Archived");
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveId = id });
        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/online-open/recall", body, user: null));
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        await CleanupAsync(id);
    }

    [Fact]
    public async Task Recall_UnknownArchive_Returns404()
    {
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new { archiveId = "ARC-NOT-EXIST" });
        var resp = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/online-open/recall", body));
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }
}
