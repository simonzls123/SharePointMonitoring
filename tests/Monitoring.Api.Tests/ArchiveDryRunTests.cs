using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 R1：策略 dry-run —— 保存/执行前预估命中，并复算访问热度条件、暴露数据可信度。
/// </summary>
public class ArchiveDryRunTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveDryRunTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static string Sfx() => Guid.NewGuid().ToString("N").Substring(0, 8);

    private async Task<(long PolicyId, string Site)> SeedAsync(int? lastAccessDays)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var site = $"https://dryrun-{Sfx()}.contoso.local";
        var now = DateTime.UtcNow;
        var p = new ArchivePolicy
        {
            Name = "dryrun-" + site, ScopeSiteUrl = site, FolderPath = "/",
            LastModifiedDays = 180, MinFileSizeMb = 10, RequireApproval = false, Enabled = true,
            LastAccessDays = lastAccessDays, CreatedAt = now, UpdatedAt = now, CreatedBy = "test"
        };
        db.ArchivePolicies.Add(p);
        await db.SaveChangesAsync();
        return (p.Id, site);
    }

    private async Task SeedScanItemAsync(long policyId, string site, string leaf, long length, string url)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        db.ArchiveScanItems.Add(new ArchiveScanItem
        {
            RunId = Guid.NewGuid(), PolicyId = policyId, SiteUrl = site,
            DirName = "sites/A/Shared Documents", LeafName = leaf, FullUrlNorm = url,
            FileLength = length, HitReason = "大于 10MB；超过 180 天未修改",
            ReviewStatus = "Pending", CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task SeedAccessAsync(string site, string collectorId, DateTime trustedSince, params (string url, DateTime? lastAccess)[] rows)
    {
        var client = _factory.CreateClient();
        var body = JsonSerializer.Serialize(new
        {
            collectorId, source = "IIS", siteUrl = site, watermarkUtc = DateTime.UtcNow, trustedSinceUtc = trustedSince,
            items = rows.Select(r => new
            {
                docUrl = r.url, lastAccessUtc = r.lastAccess, lastViewUtc = r.lastAccess, lastWriteUtc = (DateTime?)null,
                accessCount30d = r.lastAccess.HasValue ? 3 : 0, accessCount180d = r.lastAccess.HasValue ? 3 : 0, accessCount365d = r.lastAccess.HasValue ? 3 : 0
            }).ToArray()
        });
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/archive/agent/access/push") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Agent-Token", "demo-agent-token");
        (await client.SendAsync(req)).EnsureSuccessStatusCode();
    }

    private async Task CleanupAsync(params long[] policyIds)
    {
        // 数组不能出现在 EF 查询的 Contains 里（.NET 10 → ReadOnlySpan.Contains，EF 抛 TypeLoadException）
        var pidList = policyIds.ToList();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        db.ArchiveScanItems.RemoveRange(await db.ArchiveScanItems.Where(s => pidList.Contains(s.PolicyId)).ToListAsync());
        db.ArchiveScanStates.RemoveRange(await db.ArchiveScanStates.Where(s => pidList.Contains(s.PolicyId)).ToListAsync());
        db.ArchivePolicies.RemoveRange(await db.ArchivePolicies.Where(p => pidList.Contains(p.Id)).ToListAsync());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task DryRun_NoAccessCondition_CountsAllCandidates()
    {
        var (policyId, site) = await SeedAsync(lastAccessDays: null);
        await SeedScanItemAsync(policyId, site, "a.bin", 20L * 1024 * 1024, "/sites/a/shared documents/a.bin");
        await SeedScanItemAsync(policyId, site, "b.bin", 30L * 1024 * 1024, "/sites/a/shared documents/b.bin");

        var client = _factory.CreateClient();
        using var doc = JsonDocument.Parse(await client.GetStringAsync($"/api/archive/policies/{policyId}/dry-run"));
        var r = doc.RootElement;
        Assert.Equal(2, r.GetProperty("scanCandidates").GetInt32());
        Assert.Equal(2, r.GetProperty("hit").GetInt32());
        Assert.Equal(0, r.GetProperty("accessRejected").GetInt32());
        Assert.Equal(0, r.GetProperty("accessInsufficient").GetInt32());
        Assert.False(r.GetProperty("accessConditionApplied").GetBoolean());
        Assert.Equal(50L * 1024 * 1024, r.GetProperty("estimatedBytes").GetInt64());
        Assert.Equal(2, r.GetProperty("samples").GetArrayLength());

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task DryRun_WithAccessCondition_SplitsHitRejectedAndInsufficient()
    {
        var (policyId, site) = await SeedAsync(lastAccessDays: 365);
        const string hot = "/sites/a/shared documents/hot.bin";
        const string cold = "/sites/a/shared documents/cold.bin";
        const string unknown = "/sites/a/shared documents/unknown.bin";
        await SeedScanItemAsync(policyId, site, "hot.bin", 20L * 1024 * 1024, hot);
        await SeedScanItemAsync(policyId, site, "cold.bin", 30L * 1024 * 1024, cold);
        await SeedScanItemAsync(policyId, site, "unknown.bin", 40L * 1024 * 1024, unknown);
        // 可信起点存在；hot 最近访问过，cold 无访问记录（= 未访问），unknown 也按未访问算
        await SeedAccessAsync(site, "COLL-" + Sfx(), DateTime.UtcNow.AddDays(-400), (hot, DateTime.UtcNow.AddDays(-3)));

        var client = _factory.CreateClient();
        using var doc = JsonDocument.Parse(await client.GetStringAsync($"/api/archive/policies/{policyId}/dry-run"));
        var r = doc.RootElement;
        Assert.Equal(3, r.GetProperty("scanCandidates").GetInt32());
        Assert.Equal(2, r.GetProperty("hit").GetInt32());              // cold + unknown
        Assert.Equal(1, r.GetProperty("accessRejected").GetInt32());   // hot
        Assert.Equal(0, r.GetProperty("accessInsufficient").GetInt32());
        Assert.True(r.GetProperty("accessConditionApplied").GetBoolean());
        Assert.True(r.GetProperty("accessDataReliable").GetBoolean());
        Assert.Equal(70L * 1024 * 1024, r.GetProperty("estimatedBytes").GetInt64());

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task DryRun_WithoutTrustedSince_ReportsUnreliableAndInsufficient()
    {
        var (policyId, site) = await SeedAsync(lastAccessDays: 365);
        await SeedScanItemAsync(policyId, site, "x.bin", 20L * 1024 * 1024, "/sites/a/shared documents/x.bin");

        var client = _factory.CreateClient();
        using var doc = JsonDocument.Parse(await client.GetStringAsync($"/api/archive/policies/{policyId}/dry-run"));
        var r = doc.RootElement;
        Assert.Equal(0, r.GetProperty("hit").GetInt32());
        Assert.Equal(1, r.GetProperty("accessInsufficient").GetInt32());
        Assert.False(r.GetProperty("accessDataReliable").GetBoolean());   // 无可信起点 → 不可信

        await CleanupAsync(policyId);
    }

    [Fact]
    public async Task DryRun_UnknownPolicy_Returns404()
    {
        var client = _factory.CreateClient();
        var resp = await client.GetAsync("/api/archive/policies/99999999/dry-run");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, resp.StatusCode);
    }
}
