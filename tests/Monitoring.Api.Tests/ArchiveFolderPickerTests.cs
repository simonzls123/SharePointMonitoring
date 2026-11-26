using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
using Xunit.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// PRD v3 R1：策略文件夹选择器（来自最近扫描结果的目录清单 + 含子目录文件数）。
/// </summary>
public class ArchiveFolderPickerTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;
    public ArchiveFolderPickerTests(CustomWebApplicationFactory factory, ITestOutputHelper output)
    { _factory = factory; _output = output; }

    private static string Sfx() => Guid.NewGuid().ToString("N").Substring(0, 8);

    private async Task<string> SeedAsync(params (string dir, string leaf)[] files)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        var site = $"https://folders-{Sfx()}.contoso.local";
        foreach (var (dir, leaf) in files)
        {
            db.ArchiveScanItems.Add(new ArchiveScanItem
            {
                RunId = Guid.NewGuid(), PolicyId = 1, SiteUrl = site,
                DirName = dir, LeafName = leaf, FullUrlNorm = "/" + dir + "/" + leaf,
                FileLength = 1024, ReviewStatus = "Pending", CreatedAt = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync();
        return site;
    }

    private async Task CleanupAsync(string site)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MonitoringDbContext>();
        db.ArchiveScanItems.RemoveRange(await db.ArchiveScanItems.Where(s => s.SiteUrl == site).ToListAsync());
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Folders_ReturnsAncestorsWithAggregatedCounts()
    {
        var site = await SeedAsync(
            ("sites/A/Shared Documents/L1/L2", "a.bin"),
            ("sites/A/Shared Documents/L1", "b.bin"),
            ("sites/A/Shared Documents", "c.bin"));
        var client = _factory.CreateClient();

        using var doc = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/archive/policies/folders?siteUrl={Uri.EscapeDataString(site)}"));
        var folders = doc.RootElement.GetProperty("folders").EnumerateArray()
            .ToDictionary(f => f.GetProperty("path").GetString()!, f => f.GetProperty("fileCount").GetInt32());

        Assert.Equal(3, folders["/sites/A/Shared Documents"]);                 // 含子目录累计
        Assert.Equal(2, folders["/sites/A/Shared Documents/L1"]);
        Assert.Equal(1, folders["/sites/A/Shared Documents/L1/L2"]);
        Assert.Equal(3, doc.RootElement.GetProperty("scannedFolders").GetInt32());

        await CleanupAsync(site);
    }

    [Fact]
    public async Task Folders_IsSiteScoped()
    {
        var siteA = await SeedAsync(("sites/A/Shared Documents", "a.bin"));
        var siteB = await SeedAsync(("sites/B/Docs", "b.bin"));
        var client = _factory.CreateClient();

        using var docA = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/archive/policies/folders?siteUrl={Uri.EscapeDataString(siteA)}"));
        var pathsA = docA.RootElement.GetProperty("folders").EnumerateArray()
            .Select(f => f.GetProperty("path").GetString()!).ToList();
        Assert.Contains("/sites/A/Shared Documents", pathsA);
        Assert.DoesNotContain("/sites/B/Docs", pathsA);                        // 站点过滤生效

        await CleanupAsync(siteA);
        await CleanupAsync(siteB);
    }

    [Fact]
    public async Task Folders_WithoutSite_ReturnsAllSites()
    {
        var site = await SeedAsync(("sites/A/Shared Documents", "a.bin"));
        var client = _factory.CreateClient();
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/archive/policies/folders"));
        Assert.True(doc.RootElement.GetProperty("folders").GetArrayLength() > 0);
        await CleanupAsync(site);
    }

    /// <summary>
    /// 现场反馈（2026-09-19）：前端只有扁平表，太简陋。接口补树形结构供 el-tree 使用：
    /// 根节点 → 子节点嵌套，父节点 fileCount = 含子目录的文件数。
    /// </summary>
    [Fact]
    public async Task Folders_ReturnsNestedTreeWithCounts()
    {
        var site = await SeedAsync(
            ("sites/A/Shared Documents/L1/L2", "a.bin"),
            ("sites/A/Shared Documents/L1", "b.bin"),
            ("sites/A/Shared Documents", "c.bin"),
            ("sites/A/Documents", "d.bin"));
        var client = _factory.CreateClient();

        using var doc = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/archive/policies/folders?siteUrl={Uri.EscapeDataString(site)}"));
        var tree = doc.RootElement.GetProperty("tree").EnumerateArray().ToList();
        Assert.NotEmpty(tree);

        // 顶层是 /sites（因为 paths 是 server-relative 全路径），逐层向下找 /sites/A
        static JsonElement? Find(IEnumerable<JsonElement> nodes, string path)
        {
            foreach (var n in nodes)
            {
                if (n.GetProperty("path").GetString() == path) return n;
                var hit = Find(n.GetProperty("children").EnumerateArray(), path);
                if (hit != null) return hit;
            }
            return null;
        }
        var root = Find(tree, "/sites/A");
        Assert.NotNull(root);
        var children = root!.Value.GetProperty("children").EnumerateArray().ToList();
        Assert.Contains(children, c => c.GetProperty("path").GetString() == "/sites/A/Shared Documents");
        Assert.Contains(children, c => c.GetProperty("path").GetString() == "/sites/A/Documents");

        var shared = children.First(c => c.GetProperty("path").GetString() == "/sites/A/Shared Documents");
        Assert.Equal(3, shared.GetProperty("fileCount").GetInt32());          // 含子目录累计
        var l1 = shared.GetProperty("children").EnumerateArray().First();
        Assert.Equal("/sites/A/Shared Documents/L1", l1.GetProperty("path").GetString());
        Assert.Equal(2, l1.GetProperty("fileCount").GetInt32());
        Assert.Equal("/sites/A/Shared Documents/L1/L2",
            l1.GetProperty("children").EnumerateArray().First().GetProperty("path").GetString());

        await CleanupAsync(site);
    }
}
