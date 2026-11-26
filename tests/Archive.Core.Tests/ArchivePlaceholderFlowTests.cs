using System.Text;
using Archive.Core;
using Archive.Core.Abstractions;
using Archive.Core.Jobs;
using Archive.Core.Models;
using Archive.Core.Open;
using Archive.Core.SharePoint;
using Archive.Core.Storage;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R8：归档执行后必须留下**保原名占位**（不再用 .url），且占位内容可被 WFE 模块解析。
/// 这是 A13 的直接证据（真实执行路径 = ArchiveJobRunner + 网关 + 存储）。
/// </summary>
public class ArchivePlaceholderFlowTests : IDisposable
{
    private sealed class TestClock : IClock { public DateTime UtcNow { get; set; } = new(2026, 9, 19, 3, 0, 0, DateTimeKind.Utc); }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "arcph_" + Guid.NewGuid().ToString("N"));
    private readonly LocalFileSharePointGateway _gateway;
    private readonly LocalArchiveStorage _storage;

    public ArchivePlaceholderFlowTests()
    {
        _gateway = new LocalFileSharePointGateway(Path.Combine(_root, "sp"));
        _storage = new LocalArchiveStorage(Path.Combine(_root, "store"));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private async Task<JobOutcome> RunArchiveAsync(string fileName, string mode)
    {
        var list = "/sites/A/Shared Documents";
        var sru = list + "/" + fileName;
        _gateway.PutFile(sru, Encoding.UTF8.GetBytes("real document content"));
        var modified = new DateTime(2024, 3, 2, 9, 12, 0, DateTimeKind.Utc);
        _gateway.Configure(sru, o => { o.ModifiedUtc = modified; });

        var clock = new TestClock();
        var runner = new ArchiveJobRunner(_gateway, _storage, clock);
        return await runner.RunArchiveAsync(new ArchiveWorkItem
        {
            ArchiveId = "ARC-PH-" + Guid.NewGuid().ToString("N").Substring(0, 8),
            SiteUrl = "https://sp.local/sites/A",
            ServerRelativeUrl = sru,
            ListServerRelativeUrl = list,
            FileName = fileName,
            ExpectedLength = 0,
            ExpectedModifiedUtc = modified,
            PlaceholderMode = mode,
            OpenUrlBase = "http://center/api/archive/open"
        });
    }

    [Fact]
    public async Task Archive_WritesPlaceholderWithOriginalName_ReadOnlyProxy()
    {
        var outcome = await RunArchiveAsync("报表 v2.docx", PlaceholderModes.ReadOnlyProxy);

        Assert.True(outcome.Success, outcome.Message);
        Assert.NotNull(outcome.ShortcutUrl);
        Assert.EndsWith("/报表 v2.docx", outcome.ShortcutUrl);          // 保原名 + 原扩展名
        Assert.DoesNotContain(".url", outcome.ShortcutUrl);

        var file = Directory.GetFiles(Path.Combine(_root, "sp"), "报表 v2.docx", SearchOption.AllDirectories).Single();
        var content = File.ReadAllText(file);
        Assert.True(ArchivePlaceholderPlan.TryParse(content, out var info));
        Assert.Equal("报表 v2.docx", info!.FileName);
        Assert.Equal(PlaceholderModes.ReadOnlyProxy, info.Mode);
        Assert.Equal(outcome.Sha256, info.Sha256);
        Assert.StartsWith("http://center/api/archive/open/", info.OpenUrl);

        // 归档语义：真实内容已移入归档存储；原路径上是保原名占位（不再是原文件内容）
        Assert.True(await _gateway.ExistsAsync("https://sp.local/sites/A", "/sites/A/Shared Documents/报表 v2.docx"));
    }

    [Fact]
    public async Task Archive_LegacyRestorePageMode_StillWritesUrlShortcut()
    {
        var outcome = await RunArchiveAsync("legacy.docx", "RestorePage");
        Assert.True(outcome.Success, outcome.Message);
        Assert.EndsWith(".url", outcome.ShortcutUrl);

        var file = Directory.GetFiles(Path.Combine(_root, "sp"), "legacy.docx.url", SearchOption.AllDirectories).Single();
        Assert.Contains("[InternetShortcut]", File.ReadAllText(file));
    }
}
