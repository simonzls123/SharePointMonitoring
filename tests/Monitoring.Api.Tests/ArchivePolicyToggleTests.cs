using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 A22（可回滚）：策略可停用/启用；停用后 Agent 不下发该策略、手动扫描被拒绝，
/// 自动归档轮次也不会选中它——这是"关闭策略并停 Agent 后不影响 SharePoint 正常使用"的前提。
/// </summary>
public class ArchivePolicyToggleTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchivePolicyToggleTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static string Sfx() => Guid.NewGuid().ToString("N").Substring(0, 8);
    private static HttpRequestMessage Req(HttpMethod m, string url, object? body = null, bool admin = true, bool agent = false)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = JsonContent.Create(body);
        if (admin) r.Headers.Add("X-Role", "SystemAdmin");
        if (agent) r.Headers.Add("X-Agent-Token", "demo-agent-token");
        r.Headers.Add("X-User", "domain\\archadmin");
        return r;
    }

    private static object Payload(string name, string siteUrl, bool? enabled, bool autoArchive = false) => new
    {
        name, scopeSiteUrl = siteUrl, folderPath = (string?)null, scopeListUrl = (string?)null,
        lastModifiedDays = 180, createdDays = (int?)null, minFileSizeMb = 0, maxFileSizeMb = (int?)null,
        lastAccessDays = (int?)null, accessWindowDays = (int?)365, maxAccessCountInWindow = (int?)null,
        neverAccessedOnly = false, includeExtensions = ".zip", excludePaths = (string?)null,
        requireApproval = false, retentionDays = 365, dispositionAction = "None",
        autoArchive, scheduleWindow = (string?)null, placeholderMode = "ReadOnlyProxy",
        onlineOpenEnabled = true, enabled
    };

    [Fact]
    public async Task Policy_CanBeDisabledAndReEnabled_AndDisappearsFromAgentPolicyFeed()
    {
        var client = _factory.CreateClient();
        var siteUrl = "https://toggle.contoso.local/sites/" + Sfx();

        // 1) 建库时即停用
        var create = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/policies",
            Payload("停用策略-" + Sfx(), siteUrl, enabled: false, autoArchive: true)));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement;
        var policyId = created.GetProperty("id").GetInt64();
        Assert.False(created.GetProperty("enabled").GetBoolean());

        // 2) 停用策略不下发给 Agent
        var feedResp = await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/agent/policies?siteUrl={Uri.EscapeDataString(siteUrl)}", agent: true));
        Assert.Equal(HttpStatusCode.OK, feedResp.StatusCode);
        var feed = JsonDocument.Parse(await feedResp.Content.ReadAsStringAsync()).RootElement;
        Assert.DoesNotContain(feed.GetProperty("policies").EnumerateArray(),
            p => p.GetProperty("policyId").GetInt64() == policyId);

        // 3) 停用策略的手动扫描被拒绝（409 PolicyDisabled）
        var scan = await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/policies/{policyId}/scan"));
        Assert.Equal(HttpStatusCode.Conflict, scan.StatusCode);
        Assert.Contains("PolicyDisabled", await scan.Content.ReadAsStringAsync());

        // 4) 启用后再扫描（本地模拟源无该站点 → 允许执行，返回扫描结果）
        var enable = await client.SendAsync(Req(HttpMethod.Put, $"/api/archive/policies/{policyId}",
            Payload("启用策略-" + Sfx(), siteUrl, enabled: true)));
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        var scan2 = await client.SendAsync(Req(HttpMethod.Post, $"/api/archive/policies/{policyId}/scan"));
        Assert.Equal(HttpStatusCode.OK, scan2.StatusCode);

        var feedResp2 = await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/agent/policies?siteUrl={Uri.EscapeDataString(siteUrl)}", agent: true));
        Assert.Equal(HttpStatusCode.OK, feedResp2.StatusCode);
        var feed2 = JsonDocument.Parse(await feedResp2.Content.ReadAsStringAsync()).RootElement;
        Assert.Contains(feed2.GetProperty("policies").EnumerateArray(),
            p => p.GetProperty("policyId").GetInt64() == policyId);
    }

    [Fact]
    public async Task Update_WithoutEnabledField_KeepsCurrentState()
    {
        var client = _factory.CreateClient();
        var siteUrl = "https://keep.contoso.local/sites/" + Sfx();

        var create = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/policies",
            Payload("保持策略-" + Sfx(), siteUrl, enabled: false)));
        var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync()).RootElement;
        var policyId = created.GetProperty("id").GetInt64();

        // 老客户端（不带 enabled 字段）更新：必须保持停用，不能被静默打开
        var update = await client.SendAsync(Req(HttpMethod.Put, $"/api/archive/policies/{policyId}",
            Payload("改名策略-" + Sfx(), siteUrl, enabled: null)));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var policy = await db.ArchivePolicies.FirstAsync(p => p.Id == policyId);
        Assert.False(policy.Enabled);
        Assert.StartsWith("改名策略-", policy.Name);
        _output.WriteLine($"policy {policyId} enabled={policy.Enabled}");
    }

    [Fact]
    public async Task AutoArchiveRun_SkipsDisabledPolicies()
    {
        var client = _factory.CreateClient();
        var siteUrl = "https://autorun.contoso.local/sites/" + Sfx();
        var archiveId = "ARC-DISABLED-" + Sfx();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var policy = new ArchivePolicy
            {
                Name = "停用的自动归档-" + Sfx(), ScopeSiteUrl = siteUrl, Enabled = false, AutoArchive = true,
                RequireApproval = false, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            db.ArchivePolicies.Add(policy);
            await db.SaveChangesAsync();
            db.ArchiveItems.Add(new ArchiveItem
            {
                ArchiveId = archiveId, PolicyId = policy.Id, SiteUrl = siteUrl,
                OriginalUrl = siteUrl + "/a.bin", FileName = "a.bin", FileLength = 10, Status = "Approved"
            });
            await db.SaveChangesAsync();
        }

        var run = await client.SendAsync(Req(HttpMethod.Post, "/api/archive/auto-run"));
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        var body = JsonDocument.Parse(await run.Content.ReadAsStringAsync()).RootElement;
        _output.WriteLine(body.GetRawText());

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var jobs = await db.ArchiveJobs.Where(j => j.ArchiveId == archiveId).ToListAsync();
            Assert.Empty(jobs);                        // 停用策略不得产生任何任务
            var item = await db.ArchiveItems.FirstAsync(i => i.ArchiveId == archiveId);
            Assert.Equal("Approved", item.Status);     // 状态不被推进
        }
    }
}
