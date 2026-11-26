using Archive.Core.Access;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R2/R3：访问热度条件判定 + IIS 日志归一化/聚合。
/// 关键不变量：**数据不足绝不等于"没有访问"**——必须走 InsufficientData（不自动归档）。
/// </summary>
public class AccessConditionTests
{
    private static readonly DateTime Now = new(2026, 9, 19, 0, 0, 0, DateTimeKind.Utc);

    // ---------- URL 归一化 ----------

    [Theory]
    [InlineData("/sites/A/Shared%20Documents/a.docx", "/sites/a/shared documents/a.docx")]
    [InlineData("/sites/A/Shared Documents/a.docx?web=1", "/sites/a/shared documents/a.docx")]
    [InlineData("http://sp/sites/A/Shared Documents/A.DOCX", "/sites/a/shared documents/a.docx")]
    [InlineData("/sites/A//Shared Documents///a.docx#frag", "/sites/a/shared documents/a.docx")]
    [InlineData("\\sites\\A\\Docs\\a.docx", "/sites/a/docs/a.docx")]
    [InlineData("Shared Documents/a.docx", "/shared documents/a.docx")]
    [InlineData("/sites/A/Shared Documents/", "/sites/a/shared documents")]
    [InlineData("", "")]
    public void Normalize_ProducesCanonicalKey(string input, string expected)
        => Assert.Equal(expected, AccessUrlNormalizer.Normalize(input));

    // 现场事故（2026-09-22）：IIS 日志把路径里的空格记成 `+`（SharePoint 302 后的实际请求），
    // 如果不还原，访问记录与归档项/候选的键就对不上——"刚访问过"会被判成"从未访问"而被归档。
    [Theory]
    [InlineData("/sites/ArchTest01/Shared+Documents/acc-real4/acc-a.docx",
                "/sites/archtest01/shared documents/acc-real4/acc-a.docx")]
    [InlineData("http://win-0hcos5to4j1/sites/ArchTest01/Shared+Documents/a+b.docx",
                "/sites/archtest01/shared documents/a b.docx")]
    [InlineData("/sites/A/Shared%20Documents/a%2Bb.docx",
                "/sites/a/shared documents/a+b.docx")]
    public void Normalize_TreatsPlusAsSpace_ButKeepsEscapedPlus(string input, string expected)
        => Assert.Equal(expected, AccessUrlNormalizer.Normalize(input));

    [Fact]
    public void NormalizeForSite_CompletesWebRelativePaths()
    {
        Assert.Equal("/sites/a/shared documents/a.docx",
            AccessUrlNormalizer.NormalizeForSite("http://win-nc/sites/A", "/Shared Documents/a.docx"));
        Assert.Equal("/sites/a/shared documents/a.docx",
            AccessUrlNormalizer.NormalizeForSite("http://win-nc/sites/A", "/sites/A/Shared Documents/a.docx"));
    }

    // ---------- 访问条件判定 ----------

    [Fact]
    public void Evaluate_NoAccessCondition_AlwaysMatches()
        => Assert.Equal(AccessDecisionKind.Match,
            AccessConditionEvaluator.Evaluate(new AccessConditionSpec(), null, Now, null).Kind);

    [Fact]
    public void Evaluate_NoTrustedSince_IsInsufficientData()
    {
        var spec = new AccessConditionSpec { LastAccessDays = 365 };
        var d = AccessConditionEvaluator.Evaluate(spec, null, Now, trustedSinceUtc: null);
        Assert.Equal(AccessDecisionKind.InsufficientData, d.Kind);
        Assert.Contains("可信起点", d.Reason);
    }

    [Fact]
    public void Evaluate_TrustedSinceNewerThanWindow_IsInsufficientData()
    {
        var spec = new AccessConditionSpec { LastAccessDays = 365 };
        var d = AccessConditionEvaluator.Evaluate(spec, null, Now, trustedSinceUtc: Now.AddDays(-30));
        Assert.Equal(AccessDecisionKind.InsufficientData, d.Kind);
        Assert.Contains("不足以判断", d.Reason);
    }

    [Fact]
    public void Evaluate_NoRecordsWithinTrustedWindow_IsUnaccessed()
    {
        var spec = new AccessConditionSpec { LastAccessDays = 365 };
        var d = AccessConditionEvaluator.Evaluate(spec, summary: null, nowUtc: Now, trustedSinceUtc: Now.AddDays(-400));
        Assert.Equal(AccessDecisionKind.Match, d.Kind);
        Assert.Contains("未访问", d.Reason);
    }

    [Fact]
    public void Evaluate_RecentlyAccessed_DoesNotMatch()
    {
        var spec = new AccessConditionSpec { LastAccessDays = 365 };
        var summary = new DocAccessSummary { LastAccessUtc = Now.AddDays(-10) };
        var d = AccessConditionEvaluator.Evaluate(spec, summary, Now, Now.AddDays(-400));
        Assert.Equal(AccessDecisionKind.NoMatch, d.Kind);
        Assert.Contains("最近 365 天内有访问", d.Reason);
    }

    [Fact]
    public void Evaluate_OldAccess_Matches()
    {
        var spec = new AccessConditionSpec { LastAccessDays = 365 };
        var summary = new DocAccessSummary { LastAccessUtc = Now.AddDays(-400), AccessCount365d = 3 };
        Assert.Equal(AccessDecisionKind.Match, AccessConditionEvaluator.Evaluate(spec, summary, Now, Now.AddDays(-800)).Kind);
    }

    [Fact]
    public void Evaluate_NeverAccessedOnly_RejectsAccessedDocuments()
    {
        var spec = new AccessConditionSpec { NeverAccessedOnly = true, AccessWindowDays = 365 };
        var accessed = new DocAccessSummary { LastAccessUtc = Now.AddDays(-100) };
        Assert.Equal(AccessDecisionKind.NoMatch, AccessConditionEvaluator.Evaluate(spec, accessed, Now, Now.AddDays(-400)).Kind);
        Assert.Equal(AccessDecisionKind.Match, AccessConditionEvaluator.Evaluate(spec, null, Now, Now.AddDays(-400)).Kind);
    }

    [Fact]
    public void Evaluate_MaxAccessCount_UsesMatchingWindow()
    {
        var spec = new AccessConditionSpec { AccessWindowDays = 30, MaxAccessCountInWindow = 2 };
        var busy = new DocAccessSummary { LastAccessUtc = Now.AddDays(-300), AccessCount30d = 5, AccessCount365d = 9 };
        var quiet = new DocAccessSummary { LastAccessUtc = Now.AddDays(-300), AccessCount30d = 1, AccessCount365d = 1 };
        Assert.Equal(AccessDecisionKind.NoMatch, AccessConditionEvaluator.Evaluate(spec, busy, Now, Now.AddDays(-400)).Kind);
        Assert.Equal(AccessDecisionKind.Match, AccessConditionEvaluator.Evaluate(spec, quiet, Now, Now.AddDays(-400)).Kind);
    }

    // ---------- IIS 解析（用农场真实格式） ----------

    private const string FarmFields = "date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) sc-status sc-substatus sc-win32-status time-taken";

    [Fact]
    public void Parser_ReadsHeaderAndRealFarmLines()
    {
        Assert.True(IisAccessLogParser.TryParseHeader("#Fields: " + FarmFields, out var fields));
        Assert.Equal(15, fields.Length);

        // 农场真实行（迁移扫描器，应被聚合器判为噪声）
        var migration = "2026-08-26 09:18:23 fe80::bc42 GET /SPMMetaSrc20260826171155/L1-010/L2-010-000/f-001.txt - 80 - fe80::bc42 Insight.SharePoint.Migration.SourceScanner - 401 0 64 8618";
        Assert.True(IisAccessLogParser.TryParseLine(migration, fields, out var e1));
        Assert.Equal("GET", e1!.Method);
        Assert.Null(e1.UserName);
        Assert.Contains("Migration", e1.UserAgent);
        Assert.Equal(401, e1.Status);

        // 人类访问行（%20 与 + 编码）
        var human = "2026-09-18 10:00:00 192.0.2.17 GET /sites/ArchTest01/Shared%20Documents/arch-big-ArchTest01.bin - 80 CONTOSO\\svc-monitoring 192.0.2.18 Mozilla/5.0+(Windows+NT+10.0) - 200 0 0 512";
        Assert.True(IisAccessLogParser.TryParseLine(human, fields, out var e2));
        Assert.Equal("CONTOSO\\svc-monitoring", e2!.UserName);
        Assert.Equal("Mozilla/5.0 (Windows NT 10.0)", e2.UserAgent);
        Assert.True(e2.IsSuccessful);
        Assert.False(e2.IsWrite);

        Assert.False(IisAccessLogParser.TryParseLine("#Software: Microsoft Internet Information Services 10.0", fields, out _));
        Assert.False(IisAccessLogParser.TryParseLine("", fields, out _));
    }

    [Fact]
    public void Aggregator_CountsRealAccessAndFiltersNoise()
    {
        Assert.True(IisAccessLogParser.TryParseHeader("#Fields: " + FarmFields, out var fields));
        var agg = new DocAccessAggregator(Now, "http://win-nc/sites/ArchTest01", "IIS");

        void Feed(string line) { if (IisAccessLogParser.TryParseLine(line, fields, out var e)) agg.Add(e!); }

        Feed("2026-08-26 09:18:23 fe80::bc42 GET /SPMMetaSrc/x/f-001.txt - 80 - fe80::bc42 Insight.SharePoint.Migration.SourceScanner - 401 0 64 8618");   // 匿名+自动化
        Feed("2026-09-18 10:00:00 192.0.2.17 GET /sites/ArchTest01/Shared%20Documents/arch-big-ArchTest01.bin - 80 CONTOSO\\svc-monitoring 192.0.2.18 Mozilla/5.0 - 200 0 0 512");
        Feed("2026-09-18 11:00:00 192.0.2.17 GET /sites/ArchTest01/Shared%20Documents/arch-big-ArchTest01.bin - 80 CONTOSO\\svc-monitoring 192.0.2.18 Mozilla/5.0 - 200 0 0 200");
        Feed("2026-09-18 12:00:00 192.0.2.17 PUT /sites/ArchTest01/Shared%20Documents/arch-big-ArchTest01.bin - 80 CONTOSO\\svc-monitoring 192.0.2.18 Microsoft-WebDAV-MiniRedir/10.0 - 200 0 0 300");
        Feed("2026-09-18 12:30:00 192.0.2.17 GET /sites/ArchTest01/_catalogs/masterpage/contoso.master - 80 CONTOSO\\svc-monitoring 192.0.2.18 Mozilla/5.0 - 200 0 0 10");   // 系统路径
        Feed("2026-09-18 12:40:00 192.0.2.17 GET /sites/ArchTest01/SiteAssets/app.js - 80 CONTOSO\\svc-monitoring 192.0.2.18 Mozilla/5.0 - 200 0 0 10");                  // 静态资源
        Feed("2026-09-18 12:50:00 192.0.2.17 GET /sites/ArchTest01/Shared%20Documents/arch-small-ArchTest01.bin - 80 CONTOSO\\svc-monitoring 192.0.2.18 Mozilla/5.0 - 404 0 0 5");  // 失败
        Feed("2026-09-18 13:00:00 192.0.2.17 GET /prattweb - 80 CONTOSO\\svc-monitoring 192.0.2.18 Mozilla/5.0 - 200 0 0 10");                                        // 其他站点/无扩展名
        Feed("2026-09-18 13:10:00 192.0.2.17 GET /sites/ArchTest01/prattapi/menu/all - 80 CONTOSO\\svc-monitoring 192.0.2.18 Mozilla/5.0 - 200 0 0 10");              // API 端点

        var docs = agg.Build().ToList();
        var doc = Assert.Single(docs);
        Assert.Equal("/sites/archtest01/shared documents/arch-big-archtest01.bin", doc.DocUrlNorm);
        Assert.Equal(new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc), doc.LastAccessUtc);
        Assert.Equal(new DateTime(2026, 9, 18, 12, 0, 0, DateTimeKind.Utc), doc.LastWriteUtc);
        Assert.Equal(new DateTime(2026, 9, 18, 11, 0, 0, DateTimeKind.Utc), doc.LastViewUtc);
        Assert.Equal(3, doc.AccessCount30d);      // 2×GET + 1×PUT（同一文档，30 天窗口内）
        Assert.Equal(3, doc.AccessCount365d);
        Assert.True(agg.SkippedNoise >= 2);        // 匿名/自动化 + 失败请求
        Assert.True(agg.SkippedNotDocument >= 3);  // 系统路径 + 静态资源 + API 端点
        Assert.Equal(1, agg.SkippedOtherSite);     // /prattweb 不属于本站点
    }
}
