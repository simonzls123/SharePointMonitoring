using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Monitoring.Api.Services;

/// <summary>
/// 归档文件"损坏 → 修复预览"（2026-09-20，用户要求："能检查损坏就修复吗？"）。
///
/// 原则：
///  · **绝不改动归档原件**——修复只生成一份临时的"修复副本"用于预览，并在界面上明确标注"修复预览"；
///  · 能修的先修（不依赖 Office/LibreOffice）：截断/非法 XML 的 **Word 正文文本抢救**、
///    缺 [Content_Types].xml/rels 的**部件补齐**、zip 结构轻微损坏的**本地头扫描打捞**；
///  · 修不了的老实说（缺主部件、内容整体丢失）→ 提示下载，或用 Office 修复后重新归档。
///
/// 覆盖情况（对应 make-broken-samples.py 的 6 种样本）：
///  1 截断 document.xml      → ✅ 文本抢救重建
///  2 XML 未闭合/非法字符    → ✅ 文本抢救重建
///  3 缺 [Content_Types].xml → ✅（本来就能预览）补齐部件
///  4 缺 word/document.xml   → ❌ 无正文可救
///  5 zip 中部字节损坏       → ✅ 打捞可读条目（正文若可解出则重建）
///  6 关系引用错误           → ✅（本来就能预览）
/// </summary>
public static class ArchivePreviewRepair
{
    /// <summary>修复副本的标识（写进票据，内容接口据此取修复副本而不是原件）。</summary>
    public const string VariantRepair = "repair";

    /// <summary>正文抢救上限：最多解析/产出多大的 document.xml 文本（避免巨型文件把内存打爆）。</summary>
    private const int MaxDocXmlBytes = 16 * 1024 * 1024;
    /// <summary>重建后最多保留多少段（超出截断并注明）。</summary>
    private const int MaxParagraphs = 5000;

    public sealed record RepairResult(bool Repaired, byte[]? Content, string Note);

    /// <summary>
    /// 带磁盘缓存的修复：同一个归档（内容 SHA256 不变）只修一次；
    /// 修复副本落在 `&lt;PreviewCacheRoot&gt;/repair/&lt;sha&gt;.docx`，**与归档原件完全分离**。
    /// </summary>
    public static RepairResult TryRepairCached(string sha256, string? fileName, Func<Stream> openArchive, string? cacheRoot)
    {
        if (!string.IsNullOrWhiteSpace(cacheRoot) && !string.IsNullOrWhiteSpace(sha256) && sha256.Length >= 8)
        {
            var path = Path.Combine(cacheRoot!, "repair", sha256![..2], sha256 + ".docx");
            if (File.Exists(path)) return new RepairResult(true, File.ReadAllBytes(path), RepairNote);
            using var s = openArchive();
            var r = TryRepair(s, fileName);
            if (!r.Repaired || r.Content == null) return r;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, r.Content);
            }
            catch { /* 缓存失败不影响本次预览 */ }
            return r;
        }
        using var stream = openArchive();
        return TryRepair(stream, fileName);
    }

    /// <summary>缓存命中时用的固定说明（原文案在首次修复时随响应返回）。</summary>
    public const string RepairNote =
        "原文件结构损坏，当前为**修复预览**（从损坏文件中抢救出的文本；图片/表格/排版可能缺失，原归档文件未被修改）。" +
        "如需完整内容请下载后用 Office 修复。";

    /// <summary>尝试修复（当前实现覆盖 Word；其它格式先返回失败，走下载/服务端转换）。</summary>
    public static RepairResult TryRepair(Stream zipStream, string? fileName)
    {
        var ext = (Path.GetExtension(fileName ?? string.Empty) ?? string.Empty).ToLowerInvariant();
        if (ext is not (".docx" or ".docm"))
            return new RepairResult(false, null, "该格式暂不支持自动修复预览（仅 Word .docx 支持文本抢救）");

        Dictionary<string, byte[]> entries;
        try
        {
            entries = ReadEntriesTolerant(zipStream, salvage: true);
        }
        catch (Exception ex)
        {
            return new RepairResult(false, null, "打捞文件内容失败：" + ex.Message);
        }

        if (!entries.TryGetValue("word/document.xml", out var docXml) || docXml.Length == 0)
            return new RepairResult(false, null, "文件里找不到正文部件（word/document.xml），无法修复预览");

        var paragraphs = RecoverParagraphs(docXml);
        if (paragraphs.Count == 0)
            return new RepairResult(false, null, "正文里没有可抢救的文本（可能整体损坏），无法修复预览");

        var truncated = paragraphs.Count > MaxParagraphs;
        var kept = truncated ? paragraphs.Take(MaxParagraphs).ToList() : paragraphs;
        var docx = BuildMinimalDocx(kept);
        var note = $"原文件结构损坏，已从中抢救出 {kept.Count} 段文本生成**修复预览**" +
                   (truncated ? $"（超过 {MaxParagraphs} 段已截断）" : string.Empty) +
                   "；图片/表格/排版可能缺失，**原归档文件未被修改**。如需完整内容请下载后用 Office 修复。";
        return new RepairResult(true, docx, note);
    }

    /// <summary>
    /// 宽容读取 zip 条目：优先用 ZipArchive；失败（损坏）时退化为"扫描本地文件头"打捞，
    /// 只保留修复需要的少量部件，且忽略 CRC 校验错误。
    /// </summary>
    public static Dictionary<string, byte[]> ReadEntriesTolerant(Stream stream, bool salvage)
    {
        try
        {
            var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var e in zip.Entries)
            {
                if (!IsInteresting(e.FullName)) continue;
                var ms = new MemoryStream();
                try
                {
                    using var s = e.Open();
                    CopyCapped(s, ms, MaxDocXmlBytes);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    // 解压到出错点为止：**保留已解出的部分**（部分恢复 > 完全没有）
                }
                if (ms.Length > 0) map[e.FullName] = ms.ToArray();
                ms.Dispose();
            }
            if (map.Count > 0) return map;
        }
        catch { if (!salvage) throw; }
        stream.Position = 0;
        return SalvageLocalHeaders(stream);
    }

    private static bool IsInteresting(string name) =>
        name.EndsWith("word/document.xml", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("_rels/.rels", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 本地文件头打捞：按 `PK\x03\x04` 扫描，读文件头里的压缩方式/长度，用 DeflateStream 解压，
    /// 数据描述符（长度=0）时靠"读到流结束"兜底；CRC 不匹配也保留已解出的字节。
    /// </summary>
    private static Dictionary<string, byte[]> SalvageLocalHeaders(Stream stream)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var all = new MemoryStream();
        stream.CopyTo(all);
        var buf = all.ToArray();
        for (var i = 0; i + 30 < buf.Length; i++)
        {
            if (buf[i] != 0x50 || buf[i + 1] != 0x4B || buf[i + 2] != 0x03 || buf[i + 3] != 0x04) continue;
            try
            {
                var method = BitConverter.ToUInt16(buf, i + 8);
                var compSize = BitConverter.ToUInt32(buf, i + 18);
                var nameLen = BitConverter.ToUInt16(buf, i + 26);
                var extraLen = BitConverter.ToUInt16(buf, i + 28);
                if (i + 30 + nameLen + extraLen > buf.Length) continue;
                var name = Encoding.UTF8.GetString(buf, i + 30, nameLen);
                if (!IsInteresting(name) || compSize == 0 || compSize > int.MaxValue) continue;
                var dataStart = i + 30 + nameLen + extraLen;
                if (dataStart + compSize > buf.Length) continue;
                using var ms = new MemoryStream(buf, dataStart, (int)compSize);
                using var outMs = new MemoryStream();
                if (method == 8)
                {
                    try
                    {
                        using var ds = new DeflateStream(ms, CompressionMode.Decompress);
                        CopyCapped(ds, outMs, MaxDocXmlBytes);
                    }
                    catch { /* 数据损坏：保留解压到出错点为止的部分 */ }
                }
                else if (method == 0) outMs.Write(buf, dataStart, (int)compSize);
                else continue;
                if (outMs.Length > 0) map[name] = outMs.ToArray();
            }
            catch { /* 继续扫描下一个头 */ }
        }
        return map;
    }

    /// <summary>宽容提取 Word 正文文本：按 &lt;w:t&gt; 取文本、&lt;/w:p&gt; 分段，标签残缺也能出内容。</summary>
    public static List<string> RecoverParagraphs(byte[] docXml)
    {
        var text = Decode(docXml);
        var paragraphs = new List<string>();
        var cur = new StringBuilder();
        // 容错点：`<w:t>` 允许**没有闭合标签**（截断文件），此时文本取到下一个段标记或字符串末尾为止；
        // 实测：截断样本最后一段 `<w:t>第三段被截` 就是这种形态，必须也能抢救出来。
        var rx = new Regex(
            @"<w:t[^>]*>(?<t>.*?)(?:</w:t>|(?=<w:p\b|</w:body>|\z))|(?<br></w:p>|<w:br\s*/?>|</w:body>)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in rx.Matches(text))
        {
            if (m.Groups["br"].Success)
            {
                if (cur.Length > 0) { paragraphs.Add(cur.ToString()); cur.Clear(); }
                else paragraphs.Add(string.Empty);          // 保留空段落（保持大致版式）
                continue;
            }
            if (m.Groups["t"].Success) cur.Append(Unescape(m.Groups["t"].Value));
            if (paragraphs.Count > MaxParagraphs * 2) break;   // 防御性上限
        }
        if (cur.Length > 0) paragraphs.Add(cur.ToString());
        // 去掉纯空段落尾部，避免尾随大段空白
        while (paragraphs.Count > 0 && string.IsNullOrWhiteSpace(paragraphs[^1])) paragraphs.RemoveAt(paragraphs.Count - 1);
        return paragraphs;
    }

    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch { return Encoding.UTF8.GetString(bytes); }     // 非法字节：容错解码，不抛异常
    }

    private static string Unescape(string s) => s
        .Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"")
        .Replace("&apos;", "'").Replace("&amp;", "&");

    /// <summary>生成一份最小可用 docx（与冒烟样本同结构），供浏览器引擎渲染"修复预览"。</summary>
    public static byte[] BuildMinimalDocx(IEnumerable<string> paragraphs)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                "</Types>");
            Write(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                "</Relationships>");

            var body = new StringBuilder();
            body.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            body.Append("<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>");
            foreach (var p in paragraphs)
            {
                body.Append("<w:p><w:r><w:t xml:space=\"preserve\">")
                    .Append(System.Security.SecurityElement.Escape(p) ?? string.Empty)
                    .Append("</w:t></w:r></w:p>");
            }
            body.Append("</w:body></w:document>");
            Write(zip, "word/document.xml", body.ToString());
        }
        return ms.ToArray();
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        var e = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var s = e.Open();
        var b = Encoding.UTF8.GetBytes(content);
        s.Write(b, 0, b.Length);
    }

    private static void CopyCapped(Stream src, Stream dst, int cap)
    {
        var buf = new byte[64 * 1024];
        var total = 0;
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0 && total < cap)
        {
            var take = Math.Min(n, cap - total);
            dst.Write(buf, 0, take);
            total += take;
        }
    }
}
