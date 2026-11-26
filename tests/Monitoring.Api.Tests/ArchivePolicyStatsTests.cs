using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 R1-2：策略列表展示命中数、已归档数、失败数、最近扫描时间与扫描状态（一次请求返回，供列表渲染）。
/// </summary>
public class ArchivePolicyStatsTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchivePolicyStatsTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static string Sfx() => Guid.NewGuid().ToString("N").Substring(0, 8);

    [Fact]
    public async Task Policies_IncludeScanHitArchivedAndFailedCounts()
    {
        var now = DateTime.UtcNow;
        long policyId;
        var siteUrl = "https://stats-policy.contoso.local/sites/" + Sfx();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var policy = new ArchivePolicy
            { Name = "策略统计-" + Sfx(), ScopeSiteUrl = siteUrl, Enabled = true, CreatedAt = now, UpdatedAt = now };
            db.ArchivePolicies.Add(policy);
            await db.SaveChangesAsync();
            policyId = policy.Id;

            db.ArchiveScanStates.Add(new ArchiveScanState
            {
                PolicyId = policyId, SiteUrl = siteUrl, ScanStatus = "Idle",
                LastScanStartedUtc = now.AddMinutes(-30), LastScanCompletedUtc = now.AddMinutes(-25)
            });
            // 3 条待复核（命中）+ 2 条已复核通过
            for (var i = 0; i < 3; i++)
                db.ArchiveScanItems.Add(new ArchiveScanItem
                {
                    RunId = Guid.NewGuid(), PolicyId = policyId, SiteUrl = siteUrl,
                    LeafName = $"hit-{i}.bin", FullUrlNorm = $"{siteUrl}/hit-{Sfx()}-{i}.bin",
                    FileLength = 2048, ReviewStatus = "Pending", CreatedAt = now.AddMinutes(-28)
                });
            for (var i = 0; i < 2; i++)
                db.ArchiveScanItems.Add(new ArchiveScanItem
                {
                    RunId = Guid.NewGuid(), PolicyId = policyId, SiteUrl = siteUrl,
                    LeafName = $"ok-{i}.bin", FullUrlNorm = $"{siteUrl}/ok-{Sfx()}-{i}.bin",
                    FileLength = 4096, ReviewStatus = "Verified", CreatedAt = now.AddMinutes(-27)
                });
            // 4 条已归档 + 1 条失败
            for (var i = 0; i < 4; i++)
                db.ArchiveItems.Add(new ArchiveItem
                {
                    ArchiveId = "ARC-PST-" + Sfx(), PolicyId = policyId, SiteUrl = siteUrl,
                    OriginalUrl = $"{siteUrl}/a-{i}.bin", FileName = $"a-{i}.bin", FileLength = 1024,
                    Status = "Archived", ArchivedAt = now.AddMinutes(-20)
                });
            db.ArchiveItems.Add(new ArchiveItem
            {
                ArchiveId = "ARC-PST-" + Sfx(), PolicyId = policyId, SiteUrl = siteUrl,
                OriginalUrl = $"{siteUrl}/bad.bin", FileName = "bad.bin", FileLength = 1024,
                Status = "ArchiveFailed"
            });
            await db.SaveChangesAsync();
        }

        var client = _factory.CreateClient();
        // 现场（2026-09-23）：这里原来用 GetStringAsync —— 一旦返回 500，异常信息里**没有响应体**，
        // 看不到服务端堆栈，只能猜。改成把响应体一并带进断言消息（开发环境响应体就是异常堆栈）。
        using var doc = JsonDocument.Parse(await GetOkJsonAsync(client, "/api/archive/policies"));
        var root = doc.RootElement;
        Assert.True(root.GetProperty("items").GetArrayLength() > 0);

        var stat = root.GetProperty("stats").EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("policyId").GetInt64() == policyId);
        Assert.NotEqual(JsonValueKind.Undefined, stat.ValueKind);
        Assert.Equal(3, stat.GetProperty("scanHitCount").GetInt32());
        Assert.Equal(2, stat.GetProperty("verifiedCount").GetInt32());
        Assert.Equal(4, stat.GetProperty("archivedCount").GetInt32());
        Assert.Equal(1, stat.GetProperty("failedCount").GetInt32());
        Assert.Equal("Idle", stat.GetProperty("scanStatus").GetString());
        Assert.NotNull(stat.GetProperty("lastScanAt").GetString());
        _output.WriteLine(stat.GetRawText());
    }

    /// <summary>GET 并断言成功；失败时把状态码与响应体（含堆栈）一起抛出来，便于排障。</summary>
    private static async Task<string> GetOkJsonAsync(HttpClient client, string url)
    {
        using var resp = await client.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"GET {url} -> {(int)resp.StatusCode} {resp.StatusCode}\n{body}");
        return body;
    }

    [Fact]
    public async Task Policies_WithoutScanData_ReportZeroStats()
    {
        long policyId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            var policy = new ArchivePolicy
            { Name = "空策略-" + Sfx(), ScopeSiteUrl = "https://empty.contoso.local/sites/" + Sfx(), Enabled = true,
              CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.ArchivePolicies.Add(policy);
            await db.SaveChangesAsync();
            policyId = policy.Id;
        }

        var client = _factory.CreateClient();
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/archive/policies"));
        var stat = doc.RootElement.GetProperty("stats").EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("policyId").GetInt64() == policyId);
        Assert.NotEqual(JsonValueKind.Undefined, stat.ValueKind);
        Assert.Equal(0, stat.GetProperty("scanHitCount").GetInt32());
        Assert.Equal(0, stat.GetProperty("archivedCount").GetInt32());
        Assert.Equal(0, stat.GetProperty("failedCount").GetInt32());
        Assert.Equal("Idle", stat.GetProperty("scanStatus").GetString());
        Assert.Equal(JsonValueKind.Null, stat.GetProperty("lastScanAt").ValueKind);
    }
}
