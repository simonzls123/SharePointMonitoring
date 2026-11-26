using Archive.Core.Access;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R3：SPAudit 源访问聚合 + IIS 增量游标。
/// </summary>
public class AuditAccessTests
{
    private static readonly DateTime Now = new(2026, 9, 19, 0, 0, 0, DateTimeKind.Utc);
    private const string Site = "http://sp/sites/A";

    private static AuditAccessEntry E(string eventType, string doc, string user, int daysAgo = 10)
        => new() { SiteUrl = Site, EventType = eventType, DocLocation = doc, UserLogin = user, OccurredUtc = Now.AddDays(-daysAgo) };

    [Fact]
    public void Aggregator_MapsViewToRead_AndWriteEventsToWrite()
    {
        var agg = new AuditAccessAggregator(Now, Site);
        agg.Add(E("View", "/sites/A/Shared Documents/a.docx", "CONTOSO\\svc-monitoring", daysAgo: 10));
        agg.Add(E("View", "/sites/A/Shared Documents/a.docx", "CONTOSO\\svc-monitoring", daysAgo: 5));
        agg.Add(E("Update", "/sites/A/Shared Documents/a.docx", "CONTOSO\\svc-monitoring", daysAgo: 2));
        agg.Add(E("CheckIn", "/sites/A/Shared Documents/a.docx", "CONTOSO\\svc-monitoring", daysAgo: 1));

        var doc = Assert.Single(agg.Build());
        Assert.Equal("/sites/a/shared documents/a.docx", doc.DocUrlNorm);
        Assert.Equal(Now.AddDays(-1), doc.LastAccessUtc);      // 最近一次是 CheckIn（写）
        Assert.Equal(Now.AddDays(-1), doc.LastWriteUtc);
        Assert.Equal(Now.AddDays(-5), doc.LastViewUtc);
        Assert.Equal(4, doc.AccessCount30d);
        Assert.Equal("Audit", doc.Sources);
    }

    [Fact]
    public void Aggregator_SkipsSystemAccounts_SystemPaths_AndNonDocuments()
    {
        var agg = new AuditAccessAggregator(Now, Site);
        agg.Add(E("View", "/sites/A/Shared Documents/a.docx", "SHAREPOINT\\system"));       // 系统账号
        agg.Add(E("View", "/sites/A/_catalogs/masterpage/x.master", "CONTOSO\\svc-monitoring"));        // 系统路径
        agg.Add(E("View", "/sites/A/SiteAssets/app.js", "CONTOSO\\svc-monitoring"));                    // 静态资源
        agg.Add(E("View", "/sites/A/Shared Documents/folder", "CONTOSO\\svc-monitoring"));              // 无扩展名（站点/目录级）
        agg.Add(E("UnknownEvent", "/sites/A/Shared Documents/b.docx", "CONTOSO\\svc-monitoring"));      // 未映射事件
        agg.Add(new AuditAccessEntry { SiteUrl = Site, EventType = "View", DocLocation = null, UserLogin = "CONTOSO\\svc-monitoring", OccurredUtc = Now });

        Assert.Empty(agg.Build());
        Assert.Equal(1, agg.SkippedNoise);
        Assert.Equal(1, agg.SkippedUnknownEvent);
        Assert.True(agg.SkippedNotDocument >= 4);
    }

    [Fact]
    public void Aggregator_RespectsWindowCounts()
    {
        var agg = new AuditAccessAggregator(Now, Site);
        agg.Add(E("View", "/sites/A/Shared Documents/a.docx", "CONTOSO\\svc-monitoring", daysAgo: 400));  // 365 天外
        agg.Add(E("View", "/sites/A/Shared Documents/a.docx", "CONTOSO\\svc-monitoring", daysAgo: 200));  // 180 天外
        agg.Add(E("View", "/sites/A/Shared Documents/a.docx", "CONTOSO\\svc-monitoring", daysAgo: 20));   // 30 天内

        var doc = Assert.Single(agg.Build());
        // 400 天前：三个窗口都不计；200 天前：只计 365 天窗口；20 天前：三个窗口都计
        Assert.Equal(1, doc.AccessCount30d);
        Assert.Equal(1, doc.AccessCount180d);
        Assert.Equal(2, doc.AccessCount365d);
    }

    [Fact]
    public void Cursor_DetectsFirstRead_Append_AndRotation()
    {
        var cursor = new IisScanCursor();
        Assert.True(cursor.RequiresFullRead("/logs/u_ex1.log", 1000));      // 首次
        cursor.Update("/logs/u_ex1.log", 1000, 1000, Now);
        Assert.False(cursor.RequiresFullRead("/logs/u_ex1.log", 1500));     // 追加
        Assert.Equal(1000, cursor.OffsetFor("/logs/u_ex1.log"));
        Assert.True(cursor.RequiresFullRead("/logs/u_ex1.log", 200));       // 轮转/清空 → 从头读
        Assert.Equal(0, cursor.OffsetFor("/logs/u_ex2.log"));               // 新文件
    }

    [Fact]
    public void IncrementalReader_ReadsOnlyNewCompleteLines()
    {
        var path = Path.Combine(Path.GetTempPath(), "iis-inc-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            File.WriteAllText(path, "line1\nline2\npartial");
            var first = IisLogIncrementalReader.ReadBatch(path, 0, 0);
            Assert.Equal(new[] { "line1", "line2" }, first.Lines);       // 残行不消费
            Assert.Equal("partial", File.ReadAllText(path).Substring((int)first.NewOffset).Trim('\n').Trim());

            File.AppendAllText(path, "-done\nline3\n");
            var second = IisLogIncrementalReader.ReadBatch(path, first.NewOffset, 0);
            Assert.Equal(new[] { "partial-done", "line3" }, second.Lines);

            var third = IisLogIncrementalReader.ReadBatch(path, second.NewOffset, 0);
            Assert.Empty(third.Lines);                                    // 无新增 → 空读
            Assert.Equal(second.NewOffset, third.NewOffset);

            // 轮转/清空：长度小于偏移 → 从头读
            File.WriteAllText(path, "fresh\n");
            var rotated = IisLogIncrementalReader.ReadBatch(path, second.NewOffset, 0);
            Assert.True(rotated.RotationDetected);
            Assert.Equal(new[] { "fresh" }, rotated.Lines);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void IncrementalReader_RespectsMaxLines()
    {
        var path = Path.Combine(Path.GetTempPath(), "iis-max-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            File.WriteAllText(path, "a\nb\nc\nd\n");
            var r = IisLogIncrementalReader.ReadBatch(path, 0, maxLines: 2);
            Assert.Equal(new[] { "a", "b" }, r.Lines);
            Assert.True(r.ReachedMaxLines);
            var r2 = IisLogIncrementalReader.ReadBatch(path, r.NewOffset, maxLines: 2);
            Assert.Equal(new[] { "c", "d" }, r2.Lines);
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Cursor_RoundTripsThroughDisk()
    {
        var path = Path.Combine(Path.GetTempPath(), "iis-cursor-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var cursor = new IisScanCursor();
            cursor.Update("/logs/u_ex1.log", 2048, 4096, Now);
            cursor.Save(path);

            var loaded = IisScanCursor.Load(path);
            Assert.Equal(2048, loaded.OffsetFor("/logs/u_ex1.log"));
            Assert.False(loaded.RequiresFullRead("/logs/u_ex1.log", 4096));

            Assert.True(IisScanCursor.Load(path + ".missing").RequiresFullRead("/logs/x.log", 1));   // 游标缺失 → 从头读
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void Aggregator_SeededWithPreviousState_AccumulatesCounts()
    {
        // 第一轮：2 次访问
        var first = new DocAccessAggregator(Now, Site, "IIS");
        first.Add(new IisAccessEvent { Method = "GET", UriStem = "/sites/A/Shared Documents/a.docx", UserName = "CONTOSO\\svc-monitoring", Status = 200, OccurredUtc = Now.AddDays(-3) });
        first.Add(new IisAccessEvent { Method = "GET", UriStem = "/sites/A/Shared Documents/a.docx", UserName = "CONTOSO\\svc-monitoring", Status = 200, OccurredUtc = Now.AddDays(-2) });
        var seeded = first.Build().ToList();
        Assert.Equal(2, seeded[0].AccessCount30d);

        // 第二轮：带历史累计状态，只新增 1 次访问 → 累计 3
        var second = new DocAccessAggregator(Now, Site, "IIS", seeded);
        second.Add(new IisAccessEvent { Method = "PUT", UriStem = "/sites/A/Shared Documents/a.docx", UserName = "CONTOSO\\svc-monitoring", Status = 200, OccurredUtc = Now.AddDays(-1) });
        var doc = Assert.Single(second.Build());
        Assert.Equal(3, doc.AccessCount30d);
        Assert.Equal(Now.AddDays(-1), doc.LastAccessUtc);
        Assert.Equal(Now.AddDays(-2), doc.LastViewUtc);
        Assert.Equal(Now.AddDays(-1), doc.LastWriteUtc);
        Assert.Contains("IIS", doc.Sources);
    }

    [Fact]
    public void StateStore_RoundTripsAndTracksTrustedStart()
    {
        var path = Path.Combine(Path.GetTempPath(), "access-state-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new DocAccessStateStore();
            var doc = new DocAccessSummary { SiteUrl = Site, DocUrlNorm = "/sites/a/shared documents/a.docx", LastAccessUtc = Now, AccessCount30d = 5 };
            store.UpdateSite(Site, new[] { doc }, Now.AddDays(-1));
            store.Save(path);

            var loaded = DocAccessStateStore.Load(path);
            var one = Assert.Single(loaded.ForSite(Site));
            Assert.Equal(5, one.AccessCount30d);
            Assert.Equal(Now.AddDays(-1), loaded.FirstCollectedUtc[Site]);
            Assert.Empty(loaded.ForSite("http://other/sites/B"));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
