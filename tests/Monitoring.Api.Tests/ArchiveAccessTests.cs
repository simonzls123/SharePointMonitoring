using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 R3：独立访问采集组件上报 + 中心侧访问热度条件判定。
/// 关键不变量：**数据不足（无可信起点）≠ 没有访问**——必须判为 accessInsufficient 且不产生候选。
/// </summary>
public class ArchiveAccessTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveAccessTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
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

    private static string Sfx() => Guid.NewGuid().ToString("N").Substring(0, 8);

    private async Task<(long PolicyId, string Site)> SeedPolicyAsync(int? lastAccessDays, bool neverAccessedOnly = false, int? accessWindowDays = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var sfx = Sfx();
        var site = $"https://access-{sfx}.contoso.local";
        var now = DateTime.UtcNow;
        var p = new ArchivePolicy
        {
            Name = "access-" + sfx, ScopeSiteUrl = site, FolderPath = "/",
            LastModifiedDays = 0, RequireApproval = false, Enabled = true,
            LastAccessDays = lastAccessDays, NeverAccessedOnly = neverAccessedOnly, AccessWindowDays = accessWindowDays,
            CreatedAt = now, UpdatedAt = now, CreatedBy = "test"
        };
        db.ArchivePolicies.Add(p);
        await db.SaveChangesAsync();
        return (p.Id, site);
    }

    private async Task PushAsync(string collectorId, string site, DateTime trustedSince, params (string url, DateTime? lastAccess, int count30)[] items)
    {
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new
        {
            collectorId, source = "IIS", siteUrl = site,
            watermarkUtc = DateTime.UtcNow, trustedSinceUtc = trustedSince,
            items = items.Select(i => new
            {
                docUrl = i.url, lastAccessUtc = i.lastAccess, lastViewUtc = i.lastAccess, lastWriteUtc = (DateTime?)null,
                accessCount30d = i.count30, accessCount180d = i.count30, accessCount365d = i.count30
            }).ToArray()
        });
        using var res = await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/access/push", body)));
        _output.WriteLine($"push: {res.RootElement}");
    }

    private static string UploadBody(string agentId, Guid runId, string site, long policyId, string leaf)
        => JsonSerializer.Serialize(new
        {
            agentId, runId, siteUrl = site, policyId,
            items = new[] { new { dirName = "sites/A/Shared Documents", leafName = leaf, type = 0, length = 1024L, modifiedUtc = DateTime.UtcNow.AddDays(-400), createdUtc = DateTime.UtcNow.AddDays(-800) } }
        });

    private async Task<JsonDocument> UploadAsync(string agentId, string site, long policyId, string leaf)
    {
        var client = _factory.CreateClient();
        return await Json(await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/scan/fast",
            UploadBody(agentId, Guid.NewGuid(), site, policyId, leaf))));
    }

    private async Task CleanupAsync(params long[] policyIds)
    {
        // 注意：EF 查询里不能用**数组**做 Contains（.NET 10 会把「数组.Contains」编译成
        // MemoryExtensions.Contains(ReadOnlySpan<T>,T)，EF 参数提取阶段抛 TypeLoadException）。
        var pidList = policyIds.ToList();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var items = await db.ArchiveItems.Where(i => i.PolicyId != null && pidList.Contains(i.PolicyId.Value)).ToListAsync();
        var ids = items.Select(i => i.ArchiveId).ToList();
        db.ArchiveJobs.RemoveRange(await db.ArchiveJobs.Where(j => j.ArchiveId != null && ids.Contains(j.ArchiveId)).ToListAsync());
        db.ArchiveEvents.RemoveRange(await db.ArchiveEvents.Where(e => e.ArchiveId != null && ids.Contains(e.ArchiveId)).ToListAsync());
        db.ArchiveItems.RemoveRange(items);
        db.ArchiveScanItems.RemoveRange(await db.ArchiveScanItems.Where(s => pidList.Contains(s.PolicyId)).ToListAsync());
        db.ArchiveScanStates.RemoveRange(await db.ArchiveScanStates.Where(s => pidList.Contains(s.PolicyId)).ToListAsync());
        db.ArchivePolicies.RemoveRange(await db.ArchivePolicies.Where(p => pidList.Contains(p.Id)).ToListAsync());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task AccessPush_UpsertsSummary_AndCollectorHealth()
    {
        var site = $"https://access-push-{Sfx()}.contoso.local";
        var collectorId = "COLL-" + Sfx();
        var doc = "/sites/A/Shared Documents/a.docx";
        await PushAsync(collectorId, site, DateTime.UtcNow.AddDays(-400), (doc, DateTime.UtcNow.AddDays(-10), 7));

        var client = _factory.CreateClient();
        using var health = await Json(await client.GetAsync("/api/archive/access/collector-health"));
        var state = health.RootElement.GetProperty("collectors").EnumerateArray()
            .First(x => x.GetProperty("collectorId").GetString() == collectorId);
        Assert.Equal(site, state.GetProperty("siteUrl").GetString());
        Assert.True(state.GetProperty("trustedSinceUtc").GetDateTime() < DateTime.UtcNow.AddDays(-300));
        Assert.True(state.GetProperty("healthy").GetBoolean());

        // 幂等：重复推送不报错，仍是同一条汇总
        await PushAsync(collectorId, site, DateTime.UtcNow.AddDays(-400), (doc, DateTime.UtcNow.AddDays(-8), 9));
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var rows = await db.DocAccessSummaries.Where(x => x.SiteUrl == site).ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(9, row.AccessCount30d);                       // 计数取较大
        Assert.True(row.LastAccessUtc > DateTime.UtcNow.AddDays(-9)); // last 取较晚
        Assert.Contains("IIS", row.Sources);
    }

    [Fact]
    public async Task FastScan_AccessCondition_RejectsRecentlyAccessed()
    {
        var (policyId, site) = await SeedPolicyAsync(lastAccessDays: 365);
        var collectorId = "COLL-" + Sfx();
        await PushAsync(collectorId, site, DateTime.UtcNow.AddDays(-400),
            ("/sites/A/Shared Documents/hot.bin", DateTime.UtcNow.AddDays(-10), 5));

        using var res = await UploadAsync("T-ACC-1", site, policyId, "hot.bin");
        Assert.Equal(0, res.RootElement.GetProperty("accepted").GetInt32());
        Assert.Equal(1, res.RootElement.GetProperty("accessRejected").GetInt32());

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task FastScan_AccessCondition_AcceptsNeverAccessed()
    {
        var (policyId, site) = await SeedPolicyAsync(lastAccessDays: 365);
        var collectorId = "COLL-" + Sfx();
        // 只上报"可信起点"，不上报该文档的访问记录 → 视为未访问
        await PushAsync(collectorId, site, DateTime.UtcNow.AddDays(-400), ("/sites/A/Shared Documents/other.bin", DateTime.UtcNow.AddDays(-5), 1));

        using var res = await UploadAsync("T-ACC-2", site, policyId, "cold.bin");
        Assert.Equal(1, res.RootElement.GetProperty("accepted").GetInt32());
        Assert.Equal(0, res.RootElement.GetProperty("accessRejected").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var row = await db.ArchiveScanItems.SingleAsync(s => s.PolicyId == policyId);
        Assert.Contains("访问", row.HitReason);      // 命中原因里带访问判定说明
        Assert.Equal("Pending", row.ReviewStatus);

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task FastScan_AccessCondition_InsufficientData_DoesNotQueue()
    {
        var (policyId, site) = await SeedPolicyAsync(lastAccessDays: 365);   // 没有任何采集状态
        using var res = await UploadAsync("T-ACC-3", site, policyId, "unknown.bin");
        Assert.Equal(0, res.RootElement.GetProperty("accepted").GetInt32());
        Assert.Equal(1, res.RootElement.GetProperty("accessInsufficient").GetInt32());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        Assert.False(await db.ArchiveScanItems.AnyAsync(s => s.PolicyId == policyId));

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task FastScan_WithoutAccessCondition_IgnoresAccessData()
    {
        var (policyId, site) = await SeedPolicyAsync(lastAccessDays: null);
        using var res = await UploadAsync("T-ACC-4", site, policyId, "plain.bin");
        Assert.Equal(1, res.RootElement.GetProperty("accepted").GetInt32());
        Assert.Equal(0, res.RootElement.GetProperty("accessInsufficient").GetInt32());
        await CleanupAsync(policyId);
    }
}
