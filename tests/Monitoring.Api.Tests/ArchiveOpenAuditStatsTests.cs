using System.Net;
using System.Text;
using System.Text.Json;
using Archive.Core.Abstractions;
using Archive.Core.SharePoint;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 R10-4 / A19 / A20：打开观测统计（窗口内成功/权限拒绝/匿名拒绝/写尝试/未知/错误 + Top 文档）。
/// 断言只针对本用例自造的唯一 archiveId（同一测试库被同类多个用例共享，全局计数不参与断言）。
/// </summary>
public class ArchiveOpenAuditStatsTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveOpenAuditStatsTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static readonly (string, string) Agent = ("X-Agent-Token", "demo-agent-token");

    private static HttpRequestMessage Req(HttpMethod m, string url, string? user = "domain\\u1", string? body = null, bool agent = false)
    {
        var r = new HttpRequestMessage(m, url);
        if (body != null) r.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (user != null) r.Headers.Add("X-User", user);
        if (agent) r.Headers.Add(Agent.Item1, Agent.Item2);
        return r;
    }

    private async Task<string> SeedArchivedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IArchiveStorage>();
        var archiveId = "ARC-STAT-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        using (var staging = await storage.OpenStagingWriteAsync(archiveId))
            await staging.WriteAsync(Encoding.UTF8.GetBytes("stats payload"));
        Assert.True(await storage.CommitAsync(archiveId));
        db.ArchiveItems.Add(new ArchiveItem
        {
            ArchiveId = archiveId, SiteUrl = "https://stats.contoso.local/sites/A",
            OriginalUrl = "/sites/A/Shared Documents/stat.docx", FileName = "stat.docx",
            FileLength = 13, Sha256 = "sha-" + archiveId, Status = "Archived", ArchivedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        return archiveId;
    }

    private async Task<JsonElement> StatsAsync(HttpClient client, string query = "windowHours=24&top=10")
    {
        var json = await client.GetStringAsync("/api/archive/open-audit/stats?" + query);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static JsonElement? FindDoc(JsonElement stats, string archiveId)
    {
        foreach (var d in stats.GetProperty("topDocs").EnumerateArray())
            if (d.GetProperty("archiveId").GetString() == archiveId) return d;
        return null;
    }

    [Fact]
    public async Task Stats_AggregatesByResult_AndPerDocument()
    {
        var archiveId = await SeedArchivedAsync();
        var client = _factory.CreateClient();

        // 2 次成功打开（GET + HEAD）
        await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/open/{archiveId}/stat.docx"));
        await client.SendAsync(Req(HttpMethod.Head, $"/api/archive/open/{archiveId}/stat.docx"));
        // 1 次无权限（无原库权限用户）
        var deniedUser = "domain\\nobody-" + Guid.NewGuid().ToString("N").Substring(0, 6);
        using (var scope = _factory.Services.CreateScope())
        {
            var gw = Assert.IsType<LocalFileSharePointGateway>(
                scope.ServiceProvider.GetRequiredService<ISharePointGateway>());
            gw.DenyUser(deniedUser);
        }
        var forbidden = await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/open/{archiveId}/stat.docx", user: deniedUser));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        // 1 次匿名
        await client.SendAsync(Req(HttpMethod.Get, $"/api/archive/open/{archiveId}/stat.docx", user: null));
        // 1 次写尝试（WFE 模块上报）
        var denied = JsonSerializer.Serialize(new { archiveId, method = "PUT", url = "/sites/A/stat.docx", actor = "domain\\u3" });
        await client.SendAsync(Req(HttpMethod.Post, "/api/archive/agent/online-open/denied", user: null, body: denied, agent: true));

        var stats = await StatsAsync(client);
        var doc = FindDoc(stats, archiveId);
        Assert.NotNull(doc);
        var d = doc!.Value;
        Assert.Equal(5, d.GetProperty("count").GetInt32());
        Assert.Equal(2, d.GetProperty("allowed").GetInt32());
        Assert.Equal(2, d.GetProperty("denied").GetInt32());       // 无权限 + 匿名
        Assert.Equal(1, d.GetProperty("writeAttempts").GetInt32());

        // 整体口径：各结果之和 = 窗口内总数；分结果键齐全
        var total = stats.GetProperty("total").GetInt32();
        var sum = stats.GetProperty("byResult").EnumerateArray().Sum(x => x.GetProperty("count").GetInt32());
        Assert.Equal(total, sum);
        Assert.True(stats.GetProperty("writeAttempts").GetInt32() >= 1);
        Assert.True(stats.GetProperty("deniedAnonymous").GetInt32() >= 1);
        // 最近明细含本归档
        Assert.Contains(stats.GetProperty("recent").EnumerateArray(),
            r => r.GetProperty("archiveId").GetString() == archiveId);
        _output.WriteLine($"total={total} allowed={stats.GetProperty("allowed")} write={stats.GetProperty("writeAttempts")}");
    }

    [Fact]
    public async Task Stats_WindowFilter_ExcludesOlderRows()
    {
        var archiveId = "ARC-STAT-OLD-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
            db.ArchiveOpenAudits.Add(new ArchiveOpenAudit
            {
                ArchiveId = archiveId, Actor = "domain\\old", Method = "GET", Result = "Allowed",
                OccurredUtc = DateTime.UtcNow.AddHours(-48)
            });
            await db.SaveChangesAsync();
        }
        var client = _factory.CreateClient();

        var recent = await StatsAsync(client, "windowHours=24&top=50");
        Assert.Null(FindDoc(recent, archiveId));

        var wider = await StatsAsync(client, "windowHours=72&top=50");
        var doc = FindDoc(wider, archiveId);
        Assert.NotNull(doc);
        Assert.Equal(1, doc!.Value.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Stats_ClampsWindowAndTop()
    {
        var client = _factory.CreateClient();
        var zero = await StatsAsync(client, "windowHours=0&top=0");
        Assert.Equal(24, zero.GetProperty("windowHours").GetInt32());   // 0 → 默认 24 小时

        var big = await StatsAsync(client, "windowHours=100000&top=100000");
        Assert.Equal(24 * 30, big.GetProperty("windowHours").GetInt32());
        Assert.True(big.GetProperty("topDocs").GetArrayLength() <= 50);

        var one = await StatsAsync(client, "windowHours=24&top=1");
        Assert.True(one.GetProperty("topDocs").GetArrayLength() <= 1);
    }
}
