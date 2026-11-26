using Monitoring.Api.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Monitoring.Api.Tests;

/// <summary>
/// "归档文件自己的预览"（2026-09-20）单测：票据安全 + 预览方式判定 + 转换器降级。
/// 现场口径：只读预览、快（大文件流式/缓存）、稳（没装 LibreOffice 也能用，最差直接下载）。
/// </summary>
public class ArchivePreviewTests
{
    private static ArchivePreviewService NewSvc(long officeMax = 40L * 1024 * 1024, long textMax = 2L * 1024 * 1024)
        => new("unit-test-secret", "FARM-1", "Server=.;Database=x;") { MaxInlineOfficeBytes = officeMax, MaxInlineTextBytes = textMax };

    [Theory]
    [InlineData("a.pdf", "pdf")]
    [InlineData("A.PDF", "pdf")]
    [InlineData("pic.png", "image")]
    [InlineData("pic.jpeg", "image")]
    [InlineData("notes.txt", "text")]
    [InlineData("data.csv", "text")]
    [InlineData("word.docx", "docx")]
    [InlineData("book.xlsx", "xlsx")]
    [InlineData("macro.xlsm", "xlsx")]
    [InlineData("deck.pptx", "pptx")]
    [InlineData("old.xls", "download")]      // BIFF 老格式：Rust/WASM 引擎是 OOXML-only
    [InlineData("old.ppt", "download")]
    [InlineData("macro.docm", "download")]
    [InlineData("legacy.doc", "download")]
    [InlineData("archive.zip", "download")]
    [InlineData("blob.bin", "download")]
    [InlineData("noext", "download")]
    public void ResolveViewer_MapsByExtension(string name, string expected)
    {
        var (viewer, reason) = NewSvc().ResolveViewer(name, 1024);
        Assert.Equal(expected, viewer);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void ResolveViewer_LargeOfficeAndText_FallBackToDownload()
    {
        var svc = NewSvc(officeMax: 1024, textMax: 512);
        Assert.Equal("download", svc.ResolveViewer("big.docx", 4096).Viewer);
        Assert.Equal("download", svc.ResolveViewer("big.xlsx", 4096).Viewer);
        Assert.Equal("download", svc.ResolveViewer("big.txt", 4096).Viewer);
        // pdf/图片不受内联上限影响（走 Range 流式，浏览器按需取）
        Assert.Equal("pdf", svc.ResolveViewer("big.pdf", 900L * 1024 * 1024).Viewer);
        Assert.Equal("image", svc.ResolveViewer("big.png", 900L * 1024 * 1024).Viewer);
    }

    [Fact]
    public void Ticket_RoundTrips_AndBindsToArchiveId()
    {
        var svc = NewSvc();
        var t = svc.IssueTicket("ARC-1", "word.docx", "CONTOSO\\svc-monitoring");
        Assert.True(svc.TryValidateTicket(t, "ARC-1", out var user, out var file, out var variant));
        Assert.Equal("CONTOSO\\svc-monitoring", user);
        Assert.Equal("word.docx", file);
        Assert.Equal("orig", variant);
        // 修复副本票据：内容接口据此取"抢救重建"的副本（原件不动）
        var repairTicket = svc.IssueTicket("ARC-1", "word.docx", "u", null, ArchivePreviewRepair.VariantRepair);
        Assert.True(svc.TryValidateTicket(repairTicket, "ARC-1", out _, out _, out var v2));
        Assert.Equal("repair", v2);
        // 换一个 archiveId 不认（防越权拿别人的归档）
        Assert.False(svc.TryValidateTicket(t, "ARC-2", out _, out _, out _));
    }

    [Fact]
    public void Ticket_RejectsTamper_AndExpiry_AndOtherKey()
    {
        var svc = NewSvc();
        var t = svc.IssueTicket("ARC-1", "a.docx", "u");
        Assert.False(svc.TryValidateTicket(t + "x", "ARC-1", out _, out _, out _));   // 篡改签名
        Assert.False(svc.TryValidateTicket("garbage", "ARC-1", out _, out _, out _));
        Assert.False(svc.TryValidateTicket(null, "ARC-1", out _, out _, out _));
        var expired = svc.IssueTicket("ARC-1", "a.docx", "u", TimeSpan.FromSeconds(-5));
        Assert.False(svc.TryValidateTicket(expired, "ARC-1", out _, out _, out _));   // 过期
        var other = new ArchivePreviewService("another-secret", "FARM-1", "cs");      // 换密钥不认
        Assert.False(other.TryValidateTicket(t, "ARC-1", out _, out _, out _));
    }

    [Fact]
    public void ContentTypeFor_CoversOfficeAndPdf()
    {
        Assert.Equal("application/pdf", ArchivePreviewService.ContentTypeFor("a.pdf"));
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document", ArchivePreviewService.ContentTypeFor("a.docx"));
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ArchivePreviewService.ContentTypeFor("a.xlsx"));
        Assert.Equal("text/csv; charset=utf-8", ArchivePreviewService.ContentTypeFor("a.csv"));
        Assert.Equal("application/octet-stream", ArchivePreviewService.ContentTypeFor("a.bin"));
    }

    /// <summary>
    /// 大 Excel 预探测：@silurus/ooxml 的 25 万单元格上限编译在 WASM 里（JS 不可调），
    /// 我们用"读 xlsx 里 &lt;dimension&gt;"廉价判定，超了直接给下载，不让浏览器白解析。
    /// </summary>
    [Fact]
    public void ProbeXlsxCells_ReadsDimensionFromSheetXml()
    {
        static MemoryStream MakeXlsx(string dimensionRef)
        {
            var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var e = zip.CreateEntry("xl/worksheets/sheet1.xml");
                using var w = new StreamWriter(e.Open());
                w.Write($"<?xml version=\"1.0\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><dimension ref=\"{dimensionRef}\"/><sheetData/></worksheet>");
            }
            ms.Position = 0;
            return ms;
        }

        using (var small = MakeXlsx("A1:J20000"))      // 20000 行 × 10 列 = 200000 ≤ 25 万
            Assert.Equal(200_000, ArchivePreviewService.ProbeXlsxCells(small));
        using (var big = MakeXlsx("A1:J161818"))       // 161818 行 × 10 列 = 1618180 > 25 万（实测会触发引擎上限）
            Assert.Equal(1_618_180, ArchivePreviewService.ProbeXlsxCells(big));
        using (var noDim = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("not a zip")))
            Assert.Null(ArchivePreviewService.ProbeXlsxCells(noDim));
    }

    /// <summary>
    /// 损坏文件体检：要能区分"缺主部件 / XML 截断 / zip 损坏"三种，并把真实原因给用户
    /// （现场背景：浏览器引擎对损坏 docx 一律只报 "Error page size must be positive"，看不出所以然）。
    /// </summary>
    [Theory]
    [InlineData("ok")]
    [InlineData("no-content-types")]   // 实测：引擎能容忍缺 [Content_Types].xml → 体检也应判为"未发现问题"
    [InlineData("no-main-part")]
    [InlineData("truncated-xml")]
    [InlineData("not-a-zip")]
    public void ProbeOoxmlDamage_DetectsBrokenPackages(string kind)
    {
        static byte[] Build(string kind)
        {
            if (kind == "not-a-zip") return System.Text.Encoding.UTF8.GetBytes("this is not a zip file at all");
            var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                if (kind != "no-content-types")
                {
                    var ct = zip.CreateEntry("[Content_Types].xml");
                    using var w = new StreamWriter(ct.Open());
                    w.Write("<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
                }
                if (kind != "no-main-part")
                {
                    var doc = zip.CreateEntry("word/document.xml");
                    using var w = new StreamWriter(doc.Open());
                    w.Write(kind == "truncated-xml"
                        ? "<?xml version=\"1.0\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p>"
                        : "<?xml version=\"1.0\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>ok</w:t></w:r></w:p></w:body></w:document>");
                }
            }
            return ms.ToArray();
        }

        using var s = new MemoryStream(Build(kind));
        var (damaged, reason) = ArchivePreviewService.ProbeOoxmlDamage(s, "a.docx");
        if (kind is "ok" or "no-content-types")
        {
            Assert.False(damaged);
        }
        else
        {
            Assert.True(damaged);
            Assert.False(string.IsNullOrWhiteSpace(reason));
        }
    }

    /// <summary>
    /// 端到端闭环（本机）：把 `web/scripts/make-broken-samples.py` 生成的**真实损坏样本**逐个过修复，
    /// 修复副本写到 `output/preview-repair/`，供随后用浏览器引擎渲染验证（scripts/smoke-large.mjs 指向该目录）。
    /// 样本目录不存在时直接返回（不污染纯单元测试的环境）。
    /// </summary>
    [Fact]
    public void Repair_RealBrokenSamples_ProducesRenderableDocx()
    {
        var dir = FindRepoDir("web/public/samples-broken");
        Assert.True(dir != null,
            $"没找到损坏样本目录。AppContext.BaseDirectory={AppContext.BaseDirectory}；CWD={Directory.GetCurrentDirectory()}；" +
            "请先运行 web/scripts/make-broken-samples.py");
        var root = RepoRoot() ?? throw new InvalidOperationException("找不到仓库根（SharePointMonitoring.sln）");
        var outDir = Path.Combine(root, "output", "preview-repair");
        Directory.CreateDirectory(outDir);

        var repaired = 0; var unrepaired = 0;
        var report = new List<string> { "样本\t损坏判定\t是否修复\t说明" };
        foreach (var f in Directory.GetFiles(dir, "*.docx").OrderBy(x => x))
        {
            var name = Path.GetFileName(f);
            // 与产品一致的两步流程：先"体检是否损坏"，只有损坏才尝试修复
            bool damaged; string? damageReason;
            using (var probe = File.OpenRead(f))
                (damaged, damageReason) = ArchivePreviewService.ProbeOoxmlDamage(probe, name);
            if (!damaged)
            {
                report.Add($"{name}\t未发现损坏\t无需修复\t-");
                continue;
            }
            using var s = File.OpenRead(f);
            var r = ArchivePreviewRepair.TryRepair(s, name);
            if (r.Repaired && r.Content != null)
            {
                File.WriteAllBytes(Path.Combine(outDir, "repaired-" + name), r.Content);
                repaired++;
            }
            else
            {
                unrepaired++;
            }
            report.Add($"{name}\t{damageReason}\t{(r.Repaired ? "已修复" : "未修复")}\t{r.Note}");
        }
        File.WriteAllText(Path.Combine(outDir, "repair-report.txt"), string.Join("\n", report), System.Text.Encoding.UTF8);
        // 按产品流程（先体检、再修复）的期望：
        //   截断 XML、非法 XML → 检出损坏且能抢救出文本（repaired）
        //   缺 content-types、关系错误 → 体检判"未损坏"（引擎本来就能预览）
        //   缺主部件、zip 数据段损坏 → 检出轨损坏但修不了（unrepaired，如实告知）
        Assert.True(repaired >= 2, $"仅修复成功 {repaired} 个：" + string.Join(" | ", report));
        Assert.True(unrepaired >= 2, "缺主部件/zip 损坏的样本不应被判定为已修复");
    }

    private static string? FindRepoDir(string relative)
    {
        var root = RepoRoot();
        if (root == null) return null;
        var candidate = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        return Directory.Exists(candidate) ? candidate : null;
    }

    /// <summary>向上找含 SharePointMonitoring.sln 的仓库根（测试产物要落到仓库的 output/ 下）。</summary>
    private static string? RepoRoot()
    {
        // 同时从"测试程序目录"和"当前工作目录"往上找：不同宿主（VSTest/IDE）两者可能不同
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var d = new DirectoryInfo(start);
            while (d != null)
            {
                if (File.Exists(Path.Combine(d.FullName, "SharePointMonitoring.sln")))
                    return d.FullName;
                d = d.Parent;
            }
        }
        return null;
    }

    /// <summary>
    /// 损坏 → 修复：截断/非法 XML 的 Word 应能被"正文文本抢救"成一份可预览的最小 docx；
    /// 缺主部件的则老实说修不了（避免给用户假承诺）。修复副本必须**不改动原件**（这里只校验产物本身）。
    /// </summary>
    [Fact]
    public void TryRepair_RecoversTextFromTruncatedWord()
    {
        static byte[] BrokenDocx(string docXml, bool includeMainPart = true)
        {
            var ms = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                var ct = zip.CreateEntry("[Content_Types].xml");
                using (var w = new StreamWriter(ct.Open()))
                    w.Write("<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
                if (includeMainPart)
                {
                    var doc = zip.CreateEntry("word/document.xml");
                    using var w = new StreamWriter(doc.Open());
                    w.Write(docXml);
                }
            }
            ms.Position = 0;
            return ms.ToArray();
        }

        const string truncated =
            "<?xml version=\"1.0\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
            "<w:p><w:r><w:t>第一段：需要修复的文档</w:t></w:r></w:p>" +
            "<w:p><w:r><w:t>第二段：仍然能抢救出文本</w:t></w:r></w:p>" +
            "<w:p><w:r><w:t>第三段被截";

        using (var s = new MemoryStream(BrokenDocx(truncated)))
        {
            var r = ArchivePreviewRepair.TryRepair(s, "broken.docx");
            Assert.True(r.Repaired, r.Note);
            Assert.NotNull(r.Content);
            // 修复产物必须是"合法的最小 docx"，且包含抢救出的文本
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(r.Content!), System.IO.Compression.ZipArchiveMode.Read);
            var main = zip.GetEntry("word/document.xml");
            Assert.NotNull(main);
            using var reader = new StreamReader(main!.Open());
            var xml = reader.ReadToEnd();
            Assert.Contains("第一段：需要修复的文档", xml);
            Assert.Contains("第二段：仍然能抢救出文本", xml);
            Assert.Contains("第三段被截", xml);
            Assert.Contains("</w:document>", xml);          // 补齐了闭合标签
            Assert.Contains("**修复预览**", r.Note);         // 界面要明确标注"这是修复预览"
        }

        using (var s = new MemoryStream(BrokenDocx(truncated, includeMainPart: false)))
        {
            var r = ArchivePreviewRepair.TryRepair(s, "broken.docx");
            Assert.False(r.Repaired);
            Assert.Contains("无法修复预览", r.Note);
        }
    }

    [Fact]
    public void Converter_Disabled_WhenSofficeMissing_SoPreviewDegrades()
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Archive:PreviewConverter:Enabled"] = "true",
                ["Archive:PreviewConverter:SofficePath"] = @"C:\definitely\missing\soffice.exe",
                ["Archive:PreviewConverter:CacheRoot"] = Path.Combine(Path.GetTempPath(), "spm-preview-test")
            }).Build();
        var conv = new ArchivePreviewConverter(cfg, NullLogger<ArchivePreviewConverter>.Instance);
        Assert.False(conv.Enabled);                 // 找不到 soffice → 自动降级（前端兜底/下载）
        Assert.Null(conv.TryGetCached("deadbeef"));
    }
}
