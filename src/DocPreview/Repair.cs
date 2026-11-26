using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace DocPreview;

/// <summary>
/// 修复链里的 R3/R4（PRD §8.1）：<b>纯托管、不依赖 Office / LibreOffice 的抢救</b>。
///
/// 覆盖：
///  · OOXML（docx/xlsx/pptx）：宽容读 zip 条目（CRC 错误也保留已解出部分）+ 本地文件头打捞；
///  · Word：从 word/document.xml 抢救正文文本，重建一份最小 docx —— 排版/图片可能缺失，
///    但"能看内容"远好过"只能下载"；
///  · 老格式（OLE）：从复合文档里抽可打印文本（UTF-16LE / ANSI 两种编码都试）。
///
/// 铁律（PRD §8.1）：<b>绝不修改业务原文件</b>，产物只写到 DocPreview 的 cache/repair。
/// </summary>
public static class Repair
{
    public sealed record RepairResult(bool Repaired, byte[]? Content, string Note, string? Ext = null);

    public const string RepairNote =
        "原文件结构损坏，当前为**修复预览**（从损坏文件中抢救出的文本；图片/表格/排版可能缺失，原文件未被修改）。";

    private const int MaxXmlBytes = 16 * 1024 * 1024;
    private const int MaxParagraphs = 5000;

    /// <summary>带磁盘缓存的修复：同一份内容只抢修一次。</summary>
    public static RepairResult TryRepairCached(string sha256, string fileName, string sourcePath, WorkDirs dirs, RepairOptions options)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var cached = Path.Combine(dirs.RepairCache, sha256.Length >= 2 ? sha256[..2] : "00", $"{sha256}-r3{ext}");
        if (File.Exists(cached))
            return new RepairResult(true, File.ReadAllBytes(cached), RepairNote, ext);

        RepairResult result;
        using (var stream = File.OpenRead(sourcePath))
            result = TryRepair(stream, fileName, options);

        if (result is { Repaired: true, Content: not null })
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                File.WriteAllBytes(cached, result.Content);
            }
            catch { /* 缓存失败不影响本次预览 */ }
        }
        return result;
    }

    public static RepairResult TryRepair(Stream stream, string? fileName, RepairOptions options)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        if (FileProbe.IsLegacyOfficeExt(ext))
            return SalvageLegacy(stream, ext);
        if (ext is not (".docx" or ".docm" or ".dotx"))
            return new RepairResult(false, null, "该格式暂不支持文本抢救（当前覆盖 Word 与老式 Office 二进制）");

        Dictionary<string, byte[]> entries;
        try { entries = ReadEntriesTolerant(stream, salvage: true); }
        catch (Exception ex) { return new RepairResult(false, null, "打捞文件内容失败：" + ex.Message); }

        if (!entries.TryGetValue("word/document.xml", out var docXml) || docXml.Length == 0)
            return new RepairResult(false, null, "文件里找不到正文部件（word/document.xml），无法抢救");

        var paragraphs = RecoverParagraphs(docXml);
        if (paragraphs.Count == 0)
            return new RepairResult(false, null, "正文里没有可抢救的文本（可能整体损坏）");

        var truncated = paragraphs.Count > MaxParagraphs;
        var kept = truncated ? paragraphs.Take(MaxParagraphs).ToList() : paragraphs;
        var docx = BuildMinimalDocx(kept);
        var note = $"原文件结构损坏，已抢救出 {kept.Count} 段文本生成**修复预览**" +
                   (truncated ? $"（超过 {MaxParagraphs} 段已截断）" : string.Empty) +
                   "；图片/表格/排版可能缺失，原文件未被修改。";
        return new RepairResult(true, docx, note, ".docx");
    }

    /// <summary>老格式（OLE/CFB）抢救：抽可打印文本，产出纯文本供 Viewer 以文本模式显示。</summary>
    private static RepairResult SalvageLegacy(Stream stream, string ext)
    {
        try
        {
            var ms = new MemoryStream();
            stream.Position = 0;
            stream.CopyTo(ms);
            var bytes = ms.ToArray();
            var text = ExtractPrintableText(bytes);
            if (text.Length < 16)
                return new RepairResult(false, null, "老格式文件里没有可抢救的文本（可能整体损坏）");
            var note = "原文件是损坏的旧版 Office 二进制，" +
                       "已从中抢救出纯文本生成**修复预览**（排版/图片/表格全部缺失，原文件未被修改）。";
            return new RepairResult(true, Encoding.UTF8.GetBytes(text), note, ".txt");
        }
        catch (Exception ex)
        {
            return new RepairResult(false, null, "抢救老格式失败：" + ex.Message);
        }
    }

    /// <summary>从二进制里抽可打印文本：先按 UTF-16LE（Word/PPT 常用）再看 ANSI。</summary>
    private static string ExtractPrintableText(byte[] bytes)
    {
        var sb = new StringBuilder();
        var run = new StringBuilder();

        void Flush()
        {
            if (run.Length >= 12) sb.Append(run.ToString().Trim()).Append('\n');
            run.Clear();
        }

        // UTF-16LE：两个字节中高位为 0 的可见字符
        for (var i = 0; i + 1 < bytes.Length; i += 2)
        {
            var lo = bytes[i];
            var hi = bytes[i + 1];
            var c = (char)(lo | (hi << 8));
            if (hi == 0 && (c == '\r' || c == '\n' || c == '\t' || (c >= 0x20 && c < 0x7F)))
            {
                if (c is '\r' or '\n') Flush(); else run.Append(c);
            }
            else if (hi == 1 && lo >= 0x00)   // 少见的 CJK 扩展区间，忽略
            {
                Flush();
            }
            else Flush();
        }
        Flush();

        var latin = sb.ToString();
        if (latin.Length >= 16) return latin;

        // 退回 ANSI/UTF-8 可打印串
        sb.Clear();
        run.Clear();
        foreach (var b in bytes)
        {
            if (b == (byte)'\r' || b == (byte)'\n' || b == (byte)'\t' || (b >= 0x20 && b < 0x7F)) run.Append((char)b);
            else Flush();
        }
        Flush();
        return sb.ToString();
    }

    /// <summary>宽容读取 zip 条目：ZipArchive 失败时退化为"扫描本地文件头"打捞。</summary>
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
                    CopyCapped(s, ms, MaxXmlBytes);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    // 解压到出错点为止：保留已解出的部分（部分恢复 > 完全没有）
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

    /// <summary>本地文件头打捞：按 PK\x03\x04 扫描，用 DeflateStream 解压，CRC 不匹配也保留已解出字节。</summary>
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
                if (!IsInteresting(name) || compSize > int.MaxValue) continue;
                var dataStart = i + 30 + nameLen + extraLen;
                if (dataStart >= buf.Length) continue;
                // compSize == 0 表示 zip 用了"数据描述符"（长度写在实际数据之后）。
                // 这种情况直接喂给 DeflateStream，让它自己读到流结束为止 —— 这正是损坏文件打捞的关键场景。
                var available = buf.Length - dataStart;
                var length = compSize == 0 ? available : (int)Math.Min(compSize, (uint)available);
                if (length <= 0) continue;
                using var ms = new MemoryStream(buf, dataStart, length);
                using var outMs = new MemoryStream();
                if (method == 8)
                {
                    try
                    {
                        using var ds = new DeflateStream(ms, CompressionMode.Decompress);
                        CopyCapped(ds, outMs, MaxXmlBytes);
                    }
                    catch { /* 数据损坏：保留解压到出错点为止的部分 */ }
                }
                else if (method == 0) outMs.Write(buf, dataStart, length);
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
        var rx = new Regex(
            @"<w:t[^>]*>(?<t>.*?)(?:</w:t>|(?=<w:p\b|</w:body>|\z))|(?<br></w:p>|<w:br\s*/?>|</w:body>)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in rx.Matches(text))
        {
            if (m.Groups["br"].Success)
            {
                if (cur.Length > 0) { paragraphs.Add(cur.ToString()); cur.Clear(); }
                else paragraphs.Add(string.Empty);
                continue;
            }
            if (m.Groups["t"].Success) cur.Append(Unescape(m.Groups["t"].Value));
            if (paragraphs.Count > MaxParagraphs * 2) break;
        }
        if (cur.Length > 0) paragraphs.Add(cur.ToString());
        while (paragraphs.Count > 0 && string.IsNullOrWhiteSpace(paragraphs[^1])) paragraphs.RemoveAt(paragraphs.Count - 1);
        return paragraphs;
    }

    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch { return Encoding.UTF8.GetString(bytes); }
    }

    private static string Unescape(string s) => s
        .Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"")
        .Replace("&apos;", "'").Replace("&amp;", "&");

    /// <summary>生成一份最小可用 docx，供浏览器引擎渲染"修复预览"。</summary>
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
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var s = entry.Open();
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
